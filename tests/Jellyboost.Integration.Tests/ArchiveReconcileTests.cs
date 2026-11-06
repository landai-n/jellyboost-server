using System.Text.Json;
using Jellyboost.Archive;
using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using Jellyfin.Server.Integration.Tests;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>
/// A jellyboost-grab upgrade gives the file a new name: the old item goes, a new one comes, and the inventory row of the old file must not
/// stay behind. Only STS rows are ever judged, only by looking at STS, and never while the library disk looks unavailable.
/// </summary>
[Collection("Archive")]
public sealed class ArchiveReconcileTests : ArchiveTestBase, IClassFixture<ArchiveFactory>, IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public ArchiveReconcileTests(ArchiveFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
    }

    private ArchiveWorker Worker => _f.Services.GetRequiredService<ArchiveWorker>();

    private ArchiveJobStore Store => _f.Services.GetRequiredService<ArchiveJobStore>();

    private ArchiveMover Mover => _f.Services.GetRequiredService<ArchiveMover>();

    private ArchiveReconciler Reconciler => _f.Services.GetRequiredService<ArchiveReconciler>();

    private ArchivePolicy Policy => _f.Services.GetRequiredService<ArchivePolicy>();

    private FileReaderRegistry Readers => _f.Services.GetRequiredService<FileReaderRegistry>();

    public async Task InitializeAsync()
    {
        await ClientAsync();
        await Worker.Recovered;
        await Store.CancelWhereAsync(_ => true, "test cleanup");
        await WaitUntilAsync(() => Mover.CurrentJobId.Equals(Guid.Empty), "the mover to be idle");
    }

    public Task DisposeAsync()
    {
        _f.Options.LtsAwakeWindow = TimeSpan.FromMinutes(5);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task MovieUpgradeAfterRestore_DropsTheStaleRow_CarriesTheAccessTime_AndKeepsTheLtsCleanup()
    {
        var folder = await MakeLibraryAsync("up-movie", CollectionTypeOptions.movies, "Movie");
        var oldPath = Fake(Path.Combine(folder, "Up Movie (2020)", "Up Movie (2020) [Bluray-1080p].mkv"), 120_000);
        await ScanAsync();
        var oldMovie = Assert.IsType<Movie>(Library.FindByPath(oldPath, false));
        await SeedStreamsAsync(oldMovie);
        var client = await ClientAsync();

        _f.Options.LtsAwakeWindow = TimeSpan.Zero; // the LTS copy of the restore is queued for deletion, not deleted
        await ArchiveAsync(client, oldMovie.Id);
        var ltsPath = Inventory.GetByItem(oldMovie.Id)!.LtsPath;
        await RestoreAsync(client, oldMovie.Id);
        var restored = Inventory.GetByItem(oldMovie.Id)!;
        Assert.True(File.Exists(ltsPath));
        Assert.Equal(1, await PendingDeletesAsync(client));

        // jellyboost-grab deletes the old file and imports the better one under a new name
        _f.Log.Reset();
        File.Delete(oldPath);
        var newPath = Fake(Path.Combine(folder, "Up Movie (2020)", "Up Movie (2020) [Bluray-2160p].mkv"), 150_000);
        await ScanAsync();

        await WaitUntilAsync(() => Inventory.GetByFile(restored.FileId) is null, "the stale row to be removed");
        Assert.Null(Library.GetItemById(oldMovie.Id));
        var newMovie = Assert.IsType<Movie>(Library.FindByPath(newPath, false));
        await WaitUntilAsync(() => Inventory.GetByItem(newMovie.Id) is not null, "the access time to be carried over");
        var carried = Inventory.GetByItem(newMovie.Id)!;
        Assert.Equal(StorageTier.Sts, carried.Tier);
        Assert.Equal(newPath, carried.StsPath);
        Assert.Equal(newMovie.Id, carried.FileId);
        Assert.Equal(new[] { restored.LastAccess, restored.MovedAt }.Max(), carried.LastAccess);
        Assert.Null(carried.ArrSnapshot);
        Assert.DoesNotContain(Inventory.All(), r => r.StsPath == oldPath);
        Assert.Empty(_f.Log.LtsHits);

        // counts: the dead row no longer counts, and the restore hysteresis protects the new file from the policy
        var status = await GetJsonAsync(client, "Jellyboost/Archive/Status");
        Assert.Equal(0, status.GetProperty("FileStates").GetProperty("LTS").GetInt32());
        var evaluation = await Policy.EvaluateAsync(new ArchivePolicySettings(true, 0, 90, "all", 20), DateTime.UtcNow, CancellationToken.None);
        Assert.DoesNotContain(evaluation.Candidates, c => c.ItemId.Equals(newMovie.Id));
        Assert.Contains(evaluation.Excluded, c => c.ItemId.Equals(newMovie.Id) && c.Reason == "recently-accessed");

        // the LTS copy of the drained restore is still cleaned up through the pending deletes
        Assert.Equal(1, await PendingDeletesAsync(client));
        _f.Options.LtsAwakeWindow = TimeSpan.FromMinutes(5);
        Readers.NoteLtsActivity();
        await Mover.RunDeferredDeletesAsync(CancellationToken.None);
        Assert.False(File.Exists(ltsPath));
        Assert.Equal(0, await PendingDeletesAsync(client));
    }

    [Fact]
    public async Task DeleteArchived_QueuesTheLtsCopy_DropsTheRowTheItemAndTheMarkerFolder()
    {
        var folder = await MakeLibraryAsync("del-movie", CollectionTypeOptions.movies, "Movie");
        var path = Fake(Path.Combine(folder, "Del Movie (2020)", "Del Movie (2020) [Bluray-1080p].mkv"), 120_000);
        var other = Fake(Path.Combine(folder, "Kept Movie (2021)", "Kept Movie (2021) [Bluray-1080p].mkv"), 120_000);
        await ScanAsync();
        var movie = Assert.IsType<Movie>(Library.FindByPath(path, false));
        var kept = Assert.IsType<Movie>(Library.FindByPath(other, false));
        await SeedStreamsAsync(movie);
        var client = await ClientAsync();

        // a library file is not deleted here
        using (var sts = await client.DeleteAsync($"Jellyboost/Archive/Items/{kept.Id}"))
        {
            Assert.Equal(System.Net.HttpStatusCode.Conflict, sts.StatusCode);
        }

        _f.Options.LtsAwakeWindow = TimeSpan.Zero; // the archive disk "sleeps": the delete waits in the queue
        await ArchiveAsync(client, movie.Id);
        var row = Inventory.GetByItem(movie.Id)!;
        var before = await PendingDeletesAsync(client);
        _f.Log.Reset();

        using (var response = await client.DeleteAsync($"Jellyboost/Archive/Items/{movie.Id}"))
        {
            Assert.Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode);
        }

        Assert.Null(Inventory.GetByFile(row.FileId));
        Assert.Null(Library.GetItemById(movie.Id));
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        Assert.True(File.Exists(row.LtsPath)); // not yet: the disk was not woken
        Assert.Empty(_f.Log.LtsHits);
        Assert.Equal(before + 1, await PendingDeletesAsync(client));
        Assert.NotNull(Library.GetItemById(kept.Id));

        _f.Options.LtsAwakeWindow = TimeSpan.FromMinutes(5);
        Readers.NoteLtsActivity();
        await Mover.RunDeferredDeletesAsync(CancellationToken.None);
        Assert.False(File.Exists(row.LtsPath));
    }

    [Fact]
    public async Task EpisodeUpgradeAfterRestore_DropsTheStaleRow_OfThatEpisodeOnly()
    {
        var root = await AddLibraryAsync("up-show", CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
        var e1 = Fake(Path.Combine(root, "Up Show", "Season 01", "Up Show S01E01 [WEBDL-720p].mkv"), 90_001);
        var e2 = Fake(Path.Combine(root, "Up Show", "Season 01", "Up Show S01E02 [WEBDL-720p].mkv"), 90_002);
        await ScanAsync();
        var ep1 = Assert.IsType<Episode>(Library.FindByPath(e1, false));
        var ep2 = Assert.IsType<Episode>(Library.FindByPath(e2, false));
        await SeedStreamsAsync(ep1);
        await SeedStreamsAsync(ep2);
        var client = await ClientAsync();

        await ArchiveAsync(client, ep1.Id);
        await ArchiveAsync(client, ep2.Id);
        await RestoreAsync(client, ep1.Id);
        await RestoreAsync(client, ep2.Id);
        var row1 = Inventory.GetByItem(ep1.Id)!;

        _f.Log.Reset();
        File.Delete(e1);
        var n1 = Fake(Path.Combine(root, "Up Show", "Season 01", "Up Show S01E01 [Bluray-1080p].mkv"), 190_001);
        await ScanAsync();

        await WaitUntilAsync(() => Inventory.GetByFile(row1.FileId) is null, "the stale row to be removed");
        var newEp = Assert.IsType<Episode>(Library.FindByPath(n1, false));
        Assert.Equal(1, newEp.IndexNumber);
        await WaitUntilAsync(() => Inventory.GetByItem(newEp.Id) is not null, "the access time to be carried over");
        Assert.Equal(newEp.SeasonId, Inventory.GetByItem(newEp.Id)!.SeasonId);
        Assert.Equal(StorageTier.Sts, Inventory.GetByItem(newEp.Id)!.Tier);
        Assert.Equal(StorageTier.Sts, Inventory.GetByItem(ep2.Id)!.Tier); // the neighbour is untouched
        Assert.Equal(2, Inventory.GetBySeason(newEp.SeasonId).Count);
        Assert.Empty(_f.Log.LtsHits);
    }

    [Fact]
    public async Task NewFileNextToAnArchivedTitle_WarnsAndDeletesNothing()
    {
        var folder = await MakeLibraryAsync("up-archived", CollectionTypeOptions.movies, "Movie");
        var oldPath = Fake(Path.Combine(folder, "Kept Movie (2019)", "Kept Movie (2019) [Bluray-1080p].mkv"), 100_000);
        await ScanAsync();
        var movie = Assert.IsType<Movie>(Library.FindByPath(oldPath, false));
        await SeedStreamsAsync(movie);
        var client = await ClientAsync();
        await ArchiveAsync(client, movie.Id);
        await WaitUntilAsync(() => Inventory.GetByItem(movie.Id)!.Tier == StorageTier.Lts, "the archive to drain");
        var row = Inventory.GetByItem(movie.Id)!;

        _f.Log.Reset();
        var newPath = Fake(Path.Combine(folder, "Kept Movie (2019)", "Kept Movie (2019) [Bluray-2160p].mkv"), 130_000);
        await ScanAsync();

        await WaitUntilAsync(() => Reconciler.Warnings.Any(w => w.Path == newPath), "the warning");
        var warning = Reconciler.Warnings.Single(w => w.Path == newPath);
        Assert.Equal("upgrade-while-archived", warning.Kind);
        Assert.Equal(row.FileId, warning.FileId);
        Assert.Equal(StorageTier.Lts, Inventory.GetByItem(movie.Id)!.Tier);
        Assert.True(File.Exists(row.LtsPath));
        Assert.True(File.Exists(newPath));
        Assert.Equal(0, await Reconciler.ReconcileAsync(CancellationToken.None));
        Assert.Equal(StorageTier.Lts, Inventory.GetByItem(movie.Id)!.Tier);
        Assert.Single(Reconciler.Warnings, w => w.Path == newPath); // not repeated by the periodic pass
        Assert.Empty(_f.Log.LtsHits);

        var status = await GetJsonAsync(client, "Jellyboost/Archive/Status");
        Assert.Contains(status.GetProperty("Warnings").EnumerateArray(), w => w.GetProperty("Path").GetString() == newPath);

        // a different episode or movie in a shared folder is no upgrade
        await RestoreAsync(client, movie.Id);
        await WaitUntilAsync(() => !Reconciler.Warnings.Any(w => w.Path == newPath), "the warning to end with the restore");
    }

    [Fact]
    public async Task Reconcile_OnlyJudgesStsRows_AndNeverWhileTheLibraryDiskLooksGone()
    {
        var folder = await MakeLibraryAsync("up-guard", CollectionTypeOptions.movies, "Movie");
        var present = Fake(Path.Combine(folder, "Guard (2021)", "Guard (2021).mkv"), 50_000);
        await ScanAsync();
        var gone = Path.Combine(folder, "Gone (2021)", "Gone (2021).mkv");
        var ghosts = new List<StorageTier>
        {
            Row(StorageTier.Sts, gone),
            Row(StorageTier.Sts, Path.Combine(folder, "Gone (2022)", "Gone (2022).mkv")),
        };
        var elsewhere = new[] { StorageTier.Archiving, StorageTier.LtsDraining, StorageTier.Lts, StorageTier.Restoring, StorageTier.StsDraining }
            .Select(t => Row(t, Path.Combine(folder, "Other " + t, "Other.mkv")))
            .ToList();
        foreach (var row in ghosts.Concat(elsewhere))
        {
            await Inventory.UpsertAsync(row, CancellationToken.None);
        }

        var stillThere = Row(StorageTier.Sts, present);
        await Inventory.UpsertAsync(stillThere, CancellationToken.None);
        _f.Log.Reset();

        // the library root is not there (unmounted): nothing is judged
        var parked = folder + ".parked";
        Directory.Move(folder, parked);
        try
        {
            Assert.Equal(0, await Reconciler.ReconcileAsync(CancellationToken.None));
            Directory.CreateDirectory(folder); // an empty mount point
            Assert.Equal(0, await Reconciler.ReconcileAsync(CancellationToken.None));
        }
        finally
        {
            Directory.Delete(folder, true);
            Directory.Move(parked, folder);
        }

        Assert.All(ghosts.Concat(elsewhere).Append(stillThere), r => Assert.NotNull(Inventory.GetByFile(r.FileId)));

        // the root is back: only the STS rows whose file and items are gone go
        Assert.Equal(2, await Reconciler.ReconcileAsync(CancellationToken.None));
        Assert.All(ghosts, r => Assert.Null(Inventory.GetByFile(r.FileId)));
        Assert.All(elsewhere.Append(stillThere), r => Assert.NotNull(Inventory.GetByFile(r.FileId)));
        Assert.Empty(_f.Log.LtsHits);

        foreach (var row in elsewhere.Append(stillThere))
        {
            await Inventory.RemoveAsync(row.FileId, CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static StorageTier Row(string tier, string stsPath)
    {
        var id = Guid.NewGuid();
        return new StorageTier
        {
            FileId = id,
            ItemIds = JsonSerializer.Serialize(new[] { id }),
            Tier = tier,
            StsPath = stsPath,
            LtsPath = tier == StorageTier.Sts ? string.Empty : Path.Combine("lts-not-touched", Guid.NewGuid().ToString("N") + ".mkv"),
            MovedAt = DateTime.UtcNow,
        };
    }

    private Task<string> MakeLibraryAsync(string name, CollectionTypeOptions type, params string[] itemTypes)
        => AddLibraryAsync(name, type, itemTypes);

    private async Task ArchiveAsync(HttpClient client, Guid itemId)
    {
        var queued = await PostJsonAsync(client, $"Jellyboost/Archive/Items/{itemId}/Archive");
        await WaitJobAsync(queued.GetProperty("Jobs")[0].GetProperty("Id").AsGuid());
        await WaitUntilAsync(() => Inventory.GetByItem(itemId)!.Tier == StorageTier.Lts, "the archive to drain");
    }

    private async Task RestoreAsync(HttpClient client, Guid itemId)
    {
        var queued = await PostJsonAsync(client, $"Jellyboost/Archive/Items/{itemId}/Restore");
        await WaitJobAsync(queued.GetProperty("Jobs")[0].GetProperty("Id").AsGuid());
        await WaitUntilAsync(() => Inventory.GetByItem(itemId)!.Tier == StorageTier.Sts, "the restore to drain");
    }

    private async Task<int> PendingDeletesAsync(HttpClient client)
        => (await GetJsonAsync(client, "Jellyboost/Archive/Status")).GetProperty("PendingLtsDeletes").GetInt32();

    private Task WaitJobAsync(Guid id) => WaitUntilAsync(async () => (await Store.GetAsync(id))!.State == ArchiveJob.Done, $"job {id} to be done");

    private static async Task<JsonElement> PostJsonAsync(HttpClient client, string url)
    {
        using var response = await client.PostAsync(url, null);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, url + " -> " + response.StatusCode + " " + body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
        => JsonDocument.Parse(await GetAsync(client, url)).RootElement.Clone();

    private Task WaitUntilAsync(Func<bool> condition, string what) => WaitUntilAsync(() => Task.FromResult(condition()), what);

    private async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("Timed out waiting for " + what);
    }
}
