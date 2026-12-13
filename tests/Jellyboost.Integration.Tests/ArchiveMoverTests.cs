using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Archive;
using Jellyboost.Archive.Grab;
using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using Jellyfin.Server.Integration.Tests;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyboost.Integration.Tests;

/// <summary>
/// Phase 2 mover: persistent jobs, copy/verify/swap/drain, crash recovery, the moving-file matrix (play, favorite, restore,
/// STS full, verify failure), arr wiring, triggers, deferred deletes and the admin API. One server for all tests; every
/// test uses its own library and cancels leftover jobs first.
/// </summary>
[Collection("Archive")]
public sealed class ArchiveMoverTests : ArchiveTestBase, IClassFixture<ArchiveFactory>, IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public ArchiveMoverTests(ArchiveFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
    }

    private ArchiveWorker Worker => _f.Services.GetRequiredService<ArchiveWorker>();

    private ArchiveJobStore Store => _f.Services.GetRequiredService<ArchiveJobStore>();

    private ArchiveMover Mover => _f.Services.GetRequiredService<ArchiveMover>();

    private ArchiveRequestPlanner Planner => _f.Services.GetRequiredService<ArchiveRequestPlanner>();

    private ArchiveTriggers Triggers => _f.Services.GetRequiredService<ArchiveTriggers>();

    private FileReaderRegistry Readers => _f.Services.GetRequiredService<FileReaderRegistry>();

    public async ValueTask InitializeAsync()
    {
        await ClientAsync();
        await Worker.Recovered;
        Mover.PausePoint = null;
        _f.Disk.FreeBytes = null;
        _f.Grab.Reset();
        await Store.CancelWhereAsync(_ => true, "test cleanup");
        await WaitUntilAsync(() => Mover.CurrentJobId.Equals(Guid.Empty), "the mover to be idle");
    }

    public ValueTask DisposeAsync()
    {
        Mover.PausePoint = null;
        _f.Disk.FreeBytes = null;
        _f.Options.ThrottleWhileStreamingBytesPerSecond = 0;
        _f.Options.MaxAttempts = 4;
        _f.Options.ReaderLeakAge = TimeSpan.FromMinutes(10);
        _f.Options.PrewarmBytes = 0;
        _f.Options.LtsAwakeWindow = TimeSpan.FromMinutes(5);
        _f.Options.LtsDeleteWindowStartHour = -1;
        _f.Options.LtsDeleteWindowEndHour = -1;
        return ValueTask.CompletedTask;
    }

    // ---------------------------------------------------------------- 1. round trip

    [Fact]
    public async Task RoundTrip_ArchiveThenRestore_KeepsItemUserDataAndBytes_ThroughTheAdminApi()
    {
        var (movie, path, bytes) = await MakeMovieAsync("mv-roundtrip", "Round Trip (2020)", 300_000, withSubtitle: true);
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        await PostAsync(client, $"UserPlayedItems/{movie.Id}?userId={userId}");
        var before = await SnapshotAsync(client, userId, movie.Id);
        var sha = Sha(bytes);
        var subtitle = Path.ChangeExtension(path, ".en.srt");
        var subtitleText = await File.ReadAllTextAsync(subtitle);

        var queued = await PostJsonAsync(client, $"Jellyboost/Archive/Items/{movie.Id}/Archive");
        Assert.Equal(1, queued.GetProperty("Queued").GetInt32());
        var jobId = queued.GetProperty("Jobs")[0].GetProperty("Id").AsGuid();
        await WaitJobAsync(jobId, ArchiveJob.Done);

        var row = Inventory.GetByItem(movie.Id)!;
        Assert.Equal(StorageTier.Lts, row.Tier);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(subtitle));
        Assert.Equal(sha, Sha(await File.ReadAllBytesAsync(row.LtsPath)));
        Assert.False(File.Exists(row.LtsPath + ArchiveMover.PartSuffix));
        Assert.Equal(row.LtsPath, Library.GetItemById(movie.Id)!.Path);
        Assert.Equal(before.With(row.LtsPath), await SnapshotAsync(client, userId, movie.Id));
        var mediaSources = _f.Services.GetRequiredService<IMediaSourceManager>();
        Assert.Equal(Path.ChangeExtension(row.LtsPath, ".en.srt"), Assert.Single(mediaSources.GetMediaStreams(movie.Id), s => s.Type == MediaStreamType.Subtitle).Path); // rewritten when the file moved
        var tier = await GetJsonAsync(client, $"Jellyboost/Archive/Items/{movie.Id}/Tier");
        Assert.Equal("LTS", tier.GetProperty("Summary").GetString());

        // and back
        var restore = await PostJsonAsync(client, $"Jellyboost/Archive/Items/{movie.Id}/Restore");
        await WaitJobAsync(restore.GetProperty("Jobs")[0].GetProperty("Id").AsGuid(), ArchiveJob.Done);
        await WaitUntilAsync(() => Inventory.GetByItem(movie.Id)!.Tier == StorageTier.Sts, "the restore to drain");

        Assert.Equal(sha, Sha(await File.ReadAllBytesAsync(path)));
        Assert.Equal(subtitleText, await File.ReadAllTextAsync(subtitle));
        Assert.False(File.Exists(row.LtsPath), "the LTS copy is deleted once nobody reads it (LTS is awake right after a restore)");
        Assert.Equal(path, Library.GetItemById(movie.Id)!.Path);
        Assert.Equal(before, await SnapshotAsync(client, userId, movie.Id));
        Assert.Equal(subtitle, Assert.Single(mediaSources.GetMediaStreams(movie.Id), s => s.Type == MediaStreamType.Subtitle).Path);
        Assert.True((await Store.GetAsync(jobId))!.BytesDone > 0);
    }

    // ---------------------------------------------------------------- 2/3. play while archiving

    [Fact]
    public async Task PlayDuringPolicyArchive_CancelsTheJobAndTheRestOfTheSeason_DeletesThePart_StaysOnSts()
    {
        var eps = await MakeSeasonAsync("tv-policy", "Policy Show", 3, 80_000);
        var client = await ClientAsync();
        using var gate = new Gate(Mover, MoverPoints.ArchiveCopying);
        var season = Library.GetItemById(eps[0].SeasonId)!;
        var outcomes = await Planner.EnqueueAsync(season, ArchiveJob.KindArchive, ArchiveJob.OriginPolicy, null, null, CancellationToken.None);
        Assert.Equal(3, outcomes.Count);
        await gate.Reached;
        var first = Inventory.GetByItem(eps[0].Id)!;
        Assert.Equal(StorageTier.Archiving, first.Tier);
        var part = first.LtsPath + ArchiveMover.PartSuffix;
        Assert.True(File.Exists(part));

        await PlayAsync(client, eps[0].Id);
        await WaitUntilAsync(async () => (await Store.ListAsync(null, 0, 200)).Jobs.Count(j => j.State == ArchiveJob.Cancelled && eps.Any(e => e.Id.Equals(j.ItemId))) == 3, "all three policy jobs to be cancelled");
        await WaitUntilAsync(() => Inventory.GetByItem(eps[0].Id)!.Tier == StorageTier.Sts && !File.Exists(part), "the partial copy to be deleted");

        foreach (var ep in eps)
        {
            Assert.True(File.Exists(ep.Path), "still on STS: " + ep.Path);
            Assert.False(Inventory.IsArchivedItem(ep.Id));
        }

        Assert.DoesNotContain(Directory.EnumerateFiles(_f.Lts, "*" + ArchiveMover.PartSuffix, SearchOption.AllDirectories), f => f.Contains("Policy Show", StringComparison.Ordinal));
        Assert.NotNull(Inventory.GetByItem(eps[0].Id)!.LastAccess); // hysteresis: the policy sees it was just used
        await StopAsync(client, eps[0].Id);
    }

    [Fact]
    public async Task PlayDuringManualArchive_Continues_AndTheOldStsCopyIsDeletedOnlyAfterTheReaderEnds()
    {
        var (movie, path, bytes) = await MakeMovieAsync("mv-manual", "Manual Play (2021)", 120_000);
        var client = await ClientAsync();
        using var gate = new Gate(Mover, MoverPoints.ArchiveVerified);
        var job = (await Planner.EnqueueAsync(movie, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await gate.Reached;

        await PlayAsync(client, movie.Id); // a user starts playing while the admin's archive runs
        var reader = Readers.Acquire(path, ArchiveReaderKind.Stream); // direct play: the stream reads the STS copy
        await Task.Delay(300);
        Assert.Equal(ArchiveJob.Running, (await Store.GetAsync(job.Id))!.State); // a manual job is not cancelled by playback
        gate.Release();
        await WaitJobAsync(job.Id, ArchiveJob.Done);

        var row = Inventory.GetByItem(movie.Id)!;
        Assert.Equal(StorageTier.LtsDraining, row.Tier);
        Assert.True(File.Exists(path), "the STS copy stays while a reader holds it");
        Assert.Equal(row.LtsPath, Inventory.ResolveServingPath(movie.Id, path)); // new requests already read LTS
        Assert.Contains(row.FileId, Mover.DrainingFiles);

        reader.Dispose();
        await WaitUntilAsync(() => Inventory.GetByItem(movie.Id)!.Tier == StorageTier.Lts && !File.Exists(path), "the drain to delete the STS copy");
        Assert.Equal(Sha(bytes), Sha(await File.ReadAllBytesAsync(row.LtsPath)));
        await StopAsync(client, movie.Id);
    }

    // ---------------------------------------------------------------- 4. restore with a swap mid-stream

    [Fact]
    public async Task RestoreWithSwapMidStream_InFlightReaderKeepsLts_NextRangeReadsSts_LtsCopyDeletedAfterRelease()
    {
        var (movie, path, bytes) = await MakeMovieAsync("mv-midstream", "Mid Stream (2022)", 4 * 1024 * 1024);
        var client = await ClientAsync();
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(path, Directory.GetParent(Path.GetDirectoryName(path)!)!.FullName, [movie.Id]), CancellationToken.None);
        var url = $"Videos/{movie.Id}/stream?static=true&mediaSourceId={movie.Id:N}";

        using var held = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        var stream = await held.Content.ReadAsStreamAsync();
        var head = new byte[100_000];
        await stream.ReadExactlyAsync(head);
        Assert.Equal(bytes.AsSpan(0, head.Length).ToArray(), head);
        await WaitUntilAsync(() => Readers.Count(row.LtsPath) == 1, "the stream to count as a reader of the LTS copy");

        var job = (await Planner.EnqueueAsync(movie, ArchiveJob.KindRestore, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitJobAsync(job.Id, ArchiveJob.Done);

        var swapped = Inventory.GetByItem(movie.Id)!;
        Assert.Equal(StorageTier.StsDraining, swapped.Tier);
        Assert.True(File.Exists(row.LtsPath), "the in-flight reader still has the LTS copy");
        Assert.Equal(path, Inventory.ResolveServingPath(movie.Id, "stale"));

        // the next range request is resolved at request time: STS, same bytes, and LTS is not touched
        using var atime = new AtimeWatch(row.LtsPath, _f.Lts);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(1000, 1999);
        using var range = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
        Assert.Equal(bytes.AsSpan(1000, 1000).ToArray(), await range.Content.ReadAsByteArrayAsync());
        atime.AssertUntouched();

        // the in-flight reader finishes with the right bytes, then the LTS copy goes
        using var rest = new MemoryStream();
        await stream.CopyToAsync(rest);
        Assert.Equal(bytes.AsSpan(head.Length).ToArray(), rest.ToArray());
        held.Dispose();
        await WaitUntilAsync(() => Readers.Count(row.LtsPath) == 0, "the reader to end");
        await WaitUntilAsync(() => Inventory.GetByItem(movie.Id)!.Tier == StorageTier.Sts && !File.Exists(row.LtsPath), "the drain to delete the LTS copy");
        Assert.Equal(Sha(bytes), Sha(await File.ReadAllBytesAsync(path)));
    }

    // ---------------------------------------------------------------- 5/6/7. favorite, duplicates

    [Fact]
    public async Task FavoriteDuringArchive_CancelsTheJob_AndTheFileStaysOnSts()
    {
        var (movie, path, _) = await MakeMovieAsync("mv-fav-arch", "Favorite Archive (2023)", 100_000);
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        using var gate = new Gate(Mover, MoverPoints.ArchiveCopying);
        var job = (await Planner.EnqueueAsync(movie, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await gate.Reached;
        var part = Inventory.GetByItem(movie.Id)!.LtsPath + ArchiveMover.PartSuffix;
        Assert.True(File.Exists(part));

        await PostAsync(client, $"UserFavoriteItems/{movie.Id}?userId={userId}");
        await WaitJobAsync(job.Id, ArchiveJob.Cancelled);
        await WaitUntilAsync(() => Inventory.GetByItem(movie.Id)!.Tier == StorageTier.Sts && !File.Exists(part), "the partial copy to be deleted");
        Assert.True(File.Exists(path));
        Assert.False(Inventory.IsArchivedItem(movie.Id));
        (await client.DeleteAsync($"UserFavoriteItems/{movie.Id}?userId={userId}")).Dispose();
    }

    [Fact]
    public async Task FavoriteOnArchivedItem_QueuesARestoreAtTopPriority_AheadOfManualJobs()
    {
        var movies = await MakeMoviesAsync("mv-fav", [("Fav A (2020)", 60_000), ("Fav B (2020)", 60_001), ("Fav C (2020)", 60_002)]);
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        foreach (var (m, p, _) in movies)
        {
            await Archive.ArchiveFileAsync(new ArchiveFileRequest(p, Path.GetDirectoryName(Path.GetDirectoryName(p))!, [m.Id]), CancellationToken.None);
        }

        using var gate = new Gate(Mover, MoverPoints.RestoreStart, point => point.Job!.ItemId.Equals(movies[2].Item.Id));
        await Planner.EnqueueAsync(movies[2].Item, ArchiveJob.KindRestore, ArchiveJob.OriginManual, null, null, CancellationToken.None); // C keeps the mover busy
        await gate.Reached;
        var b = (await Planner.EnqueueAsync(movies[1].Item, ArchiveJob.KindRestore, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;

        await PostAsync(client, $"UserFavoriteItems/{movies[0].Item.Id}?userId={userId}");
        await WaitUntilAsync(async () => (await Store.ListAsync(null, 0, 50)).Jobs.Any(j => j.ItemId.Equals(movies[0].Item.Id) && j.Kind == ArchiveJob.KindRestore), "the favorite restore to be queued");
        var a = (await Store.ListAsync(null, 0, 50)).Jobs.Single(j => j.ItemId.Equals(movies[0].Item.Id));
        Assert.Equal(ArchiveJob.PriorityFavorite, a.Priority);
        Assert.Equal(ArchiveJob.OriginFavorite, a.Origin);

        gate.Release();
        await WaitJobAsync(a.Id, ArchiveJob.Done);
        await WaitJobAsync(b.Id, ArchiveJob.Done);
        Assert.True((await Store.GetAsync(a.Id))!.StartedAt < (await Store.GetAsync(b.Id))!.StartedAt, "the favorite restore ran before the manual one");
        (await client.DeleteAsync($"UserFavoriteItems/{movies[0].Item.Id}?userId={userId}")).Dispose();
    }

    [Fact]
    public async Task DuplicateRestore_IsDeduplicatedByFile_KeepingTheHighestPriority()
    {
        var (movie, path, _) = await MakeMovieAsync("mv-dup", "Duplicate Restore (2020)", 70_000);
        var client = await ClientAsync();
        await Archive.ArchiveFileAsync(new ArchiveFileRequest(path, Path.GetDirectoryName(Path.GetDirectoryName(path))!, [movie.Id]), CancellationToken.None);
        using var gate = new Gate(Mover, MoverPoints.RestoreStart);

        var first = await PostJsonAsync(client, $"Jellyboost/Archive/Items/{movie.Id}/Restore");
        await gate.Reached;
        var second = await PostJsonAsync(client, $"Jellyboost/Archive/Items/{movie.Id}/Restore");
        Assert.Equal(1, first.GetProperty("Queued").GetInt32());
        Assert.Equal(0, second.GetProperty("Queued").GetInt32());
        Assert.Equal(1, second.GetProperty("Merged").GetInt32());
        Assert.Equal(first.GetProperty("Jobs")[0].GetProperty("Id").AsGuid(), second.GetProperty("Jobs")[0].GetProperty("Id").AsGuid());

        var result = await Planner.EnqueueFilesAsync(Planner.Expand(movie), ArchiveJob.KindRestore, ArchiveJob.OriginFavorite, null, null, null, CancellationToken.None);
        Assert.Equal("merged", result.Single().Outcome);
        Assert.Equal(ArchiveJob.PriorityFavorite, result.Single().Job!.Priority);
        Assert.Single((await Store.ListAsync(null, 0, 50)).Jobs, j => j.ItemId.Equals(movie.Id) && ArchiveJob.IsActive(j.State));
        gate.Release();
        await WaitJobAsync(first.GetProperty("Jobs")[0].GetProperty("Id").AsGuid(), ArchiveJob.Done);
    }

    // ---------------------------------------------------------------- 8. STS full

    [Fact]
    public async Task StsFull_RestoreIsDeferred_PlayStillWorksFromLts_AndRunsOnceThereIsRoom()
    {
        var (movie, path, bytes) = await MakeMovieAsync("mv-stsfull", "Sts Full (2020)", 90_000);
        var client = await ClientAsync();
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(path, Path.GetDirectoryName(Path.GetDirectoryName(path))!, [movie.Id]), CancellationToken.None);
        _f.Disk.Prefix = _f.Sts;
        _f.Disk.FreeBytes = 1000;

        var job = (await Planner.EnqueueAsync(movie, ArchiveJob.KindRestore, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitUntilAsync(async () => (await Store.GetAsync(job.Id))!.LastError?.Contains("free space", StringComparison.Ordinal) == true, "the restore to be deferred");
        var deferred = (await Store.GetAsync(job.Id))!;
        Assert.Equal(ArchiveJob.Queued, deferred.State);
        Assert.Equal(0, deferred.Attempts); // not a failure
        Assert.True(deferred.NextAttemptAt > DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(StorageTier.Lts, Inventory.GetByItem(movie.Id)!.Tier);
        Assert.False(File.Exists(path));
        Assert.Equal(bytes, await client.GetByteArrayAsync($"Videos/{movie.Id}/stream?static=true&mediaSourceId={movie.Id:N}")); // still playable from LTS

        _f.Disk.FreeBytes = null;
        await Store.UpdateAsync(job.Id, j => j.NextAttemptAt = null);
        await WaitJobAsync(job.Id, ArchiveJob.Done);
        await WaitUntilAsync(() => Inventory.GetByItem(movie.Id)!.Tier == StorageTier.Sts, "the restore to drain");
        Assert.Equal(Sha(bytes), Sha(await File.ReadAllBytesAsync(path)));
        Assert.False(File.Exists(row.LtsPath));
    }

    // ---------------------------------------------------------------- 8b. LTS full

    [Fact]
    public async Task LtsFull_ArchiveWaitsForSpace_StatusSaysSo_AndItCompletesOnceThereIsRoom()
    {
        var (movie, path, bytes) = await MakeMovieAsync("mv-ltsfull", "Lts Full (2020)", 90_000);
        var client = await ClientAsync();
        _f.Disk.Prefix = _f.Lts;
        _f.Disk.FreeBytes = 1000;
        _f.Log.Reset();

        var job = (await Planner.EnqueueAsync(movie, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitUntilAsync(async () => (await Store.GetAsync(job.Id))!.DeferReason == ArchiveJob.DeferLtsSpace, "the archive to be deferred for space");
        var waiting = (await Store.GetAsync(job.Id))!;
        Assert.Equal(ArchiveJob.Queued, waiting.State);
        Assert.Equal(0, waiting.Attempts);
        Assert.Equal(bytes.Length, waiting.BytesTotal);
        Assert.True(waiting.NextAttemptAt > DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(StorageTier.Sts, Inventory.GetByItem(movie.Id)?.Tier ?? StorageTier.Sts);
        Assert.True(File.Exists(path));
        Assert.True(_f.Log.LtsHits.Count == 0, "LTS hits while waiting for space:\n" + string.Join("\n", _f.Log.LtsHits.Distinct()));

        var status = await GetJsonAsync(client, "Jellyboost/Archive/Status");
        Assert.True(status.GetProperty("LtsFull").GetBoolean());
        var ws = status.GetProperty("WaitingForSpace");
        Assert.Equal(1, ws.GetProperty("Jobs").GetInt32());
        Assert.Equal(bytes.Length, ws.GetProperty("BytesNeeded").GetInt64());
        Assert.Equal(1000, ws.GetProperty("FreeBytes").GetInt64());
        var listed = (await GetJsonAsync(client, "Jellyboost/Archive/Jobs?state=queued")).GetProperty("Items").EnumerateArray().Single(j => job.Id.Equals(j.GetProperty("Id").AsGuid()));
        Assert.Equal("lts-space", listed.GetProperty("DeferReason").GetString());

        _f.Disk.FreeBytes = null;
        await Store.UpdateAsync(job.Id, j => j.NextAttemptAt = null);
        await WaitJobAsync(job.Id, ArchiveJob.Done);
        Assert.Null((await Store.GetAsync(job.Id))!.DeferReason);
        var after = await GetJsonAsync(client, "Jellyboost/Archive/Status");
        Assert.False(after.GetProperty("LtsFull").GetBoolean());
        Assert.False(after.TryGetProperty("WaitingForSpace", out var gone) && gone.ValueKind != JsonValueKind.Null);
        Assert.Equal(Sha(bytes), Sha(await File.ReadAllBytesAsync(Inventory.GetByItem(movie.Id)!.LtsPath)));
    }

    [Fact]
    public async Task DiskFullDuringTheCopy_IsADeferral_NotAFailure_AndThePartialIsRemoved()
    {
        var (movie, path, bytes) = await MakeMovieAsync("mv-enospc", "Enospc (2020)", 90_000);
        var fail = true;
        string? part = null;
        Mover.PausePoint = (p, _) =>
        {
            if (p.Name == MoverPoints.ArchiveCopying && fail)
            {
                part = Inventory.GetByFile(p.FileId)!.LtsPath + ArchiveMover.PartSuffix;
                throw new IOException("No space left on device", 28); // errno ENOSPC, as .NET reports it on Linux
            }

            return Task.CompletedTask;
        };

        var job = (await Planner.EnqueueAsync(movie, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitUntilAsync(async () => (await Store.GetAsync(job.Id))!.DeferReason == ArchiveJob.DeferLtsSpace, "the archive to be deferred after the disk filled");
        var waiting = (await Store.GetAsync(job.Id))!;
        Assert.Equal(ArchiveJob.Queued, waiting.State);
        Assert.Equal(0, waiting.Attempts); // not counted toward MaxAttempts
        Assert.True(waiting.NextAttemptAt > DateTime.UtcNow.AddMinutes(1));
        Assert.NotNull(part);
        Assert.False(File.Exists(part));
        Assert.True(File.Exists(path));
        Assert.Equal(StorageTier.Sts, Inventory.GetByItem(movie.Id)!.Tier);

        fail = false;
        await Store.UpdateAsync(job.Id, j => j.NextAttemptAt = null);
        await WaitJobAsync(job.Id, ArchiveJob.Done);
        Assert.Equal(Sha(bytes), Sha(await File.ReadAllBytesAsync(Inventory.GetByItem(movie.Id)!.LtsPath)));
    }

    [Fact]
    public void DiskFull_IsRecognizedByErrno_AndThroughWrappers()
    {
        Assert.True(ArchiveDiskFull.IsDiskFull(new IOException("full", 28)));
        Assert.True(ArchiveDiskFull.IsDiskFull(new InvalidOperationException("x", new IOException("full", 28))));
        Assert.False(ArchiveDiskFull.IsDiskFull(new IOException("other", 5)));
        Assert.False(ArchiveDiskFull.IsDiskFull(new InvalidOperationException("x")));
    }

    // ---------------------------------------------------------------- 9. verify failure

    [Fact]
    public async Task VerifyFailure_LeavesTheServingPathAlone_IsRetried_ThenFailed()
    {
        var (movie, path, bytes) = await MakeMovieAsync("mv-verify", "Verify Failure (2020)", 90_000);
        var (flaky, flakyPath, _) = await MakeMovieAsync("mv-verify2", "Flaky Once (2020)", 90_001);
        var corruptions = 0;
        var servingAlwaysSts = true;
        Mover.PausePoint = async (p, ct) =>
        {
            if (p.Name != MoverPoints.ArchiveCopied)
            {
                return;
            }

            var row = Inventory.GetByFile(p.FileId)!;
            servingAlwaysSts &= Inventory.ResolveServingPath(p.FileId, "x") == row.StsPath;
            if (p.FileId.Equals(flaky.Id) && corruptions >= 1)
            {
                return; // the flaky file is damaged on the first attempt only
            }

            corruptions++;
            var part = row.LtsPath + ArchiveMover.PartSuffix;
            var damaged = await File.ReadAllBytesAsync(part, ct);
            damaged[damaged.Length / 2] ^= 0xFF;
            await File.WriteAllBytesAsync(part, damaged, ct);
        };

        // 1. damaged on the first attempt only: retried with back-off, then done
        var flakyJob = (await Planner.EnqueueAsync(flaky, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitJobAsync(flakyJob.Id, ArchiveJob.Done);
        Assert.Equal(1, (await Store.GetAsync(flakyJob.Id))!.Attempts);
        Assert.Equal(StorageTier.Lts, Inventory.GetByItem(flaky.Id)!.Tier);
        Assert.False(File.Exists(flakyPath));

        // 2. always damaged: serving path unchanged on every attempt, then failed for an admin
        _f.Options.MaxAttempts = 3;
        var job = (await Planner.EnqueueAsync(movie, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitJobAsync(job.Id, ArchiveJob.Failed);
        var failed = (await Store.GetAsync(job.Id))!;
        Assert.Equal(3, failed.Attempts);
        Assert.Contains("mismatch", failed.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.True(servingAlwaysSts);
        Assert.Equal(StorageTier.Sts, Inventory.GetByItem(movie.Id)!.Tier);
        Assert.Equal(Sha(bytes), Sha(await File.ReadAllBytesAsync(path)));
        Assert.False(Inventory.IsArchivedItem(movie.Id));
        Assert.DoesNotContain(Directory.EnumerateFiles(_f.Lts, "*" + ArchiveMover.PartSuffix, SearchOption.AllDirectories), f => f.Contains("Verify Failure", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- 10. crash recovery

    [Fact]
    public async Task CrashInEachState_RecoveryRestoresTheInvariant()
    {
        var movies = await MakeMoviesAsync("mv-crash", [("Crash Archiving (2020)", 50_000), ("Crash Restoring (2020)", 50_001), ("Crash LtsDraining (2020)", 50_002), ("Crash StsDraining (2020)", 50_003)]);
        var lib = Path.GetDirectoryName(Path.GetDirectoryName(movies[0].Path))!;
        static Func<MoverPoint, CancellationToken, Task> CrashAt(string name) => (p, ct) => p.Name == name ? Task.FromException(new MoverCrashException()) : Task.CompletedTask;

        // ARCHIVING: killed after the copy, before the verify
        Mover.PausePoint = CrashAt(MoverPoints.ArchiveCopied);
        var a = movies[0];
        var jobA = (await Planner.EnqueueAsync(a.Item, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitUntilAsync(() => Inventory.GetByItem(a.Item.Id)?.Tier == StorageTier.Archiving && File.Exists(Inventory.GetByItem(a.Item.Id)!.LtsPath + ArchiveMover.PartSuffix), "the crash in ARCHIVING");
        await WaitUntilAsync(() => Mover.CurrentJobId.Equals(Guid.Empty), "the crashed job to be dropped");
        Assert.Equal(ArchiveJob.Running, (await Store.GetAsync(jobA.Id))!.State);

        // RESTORING: killed after the copy back
        var partA = Inventory.GetByItem(a.Item.Id)!.LtsPath + ArchiveMover.PartSuffix;
        var b = movies[1];
        Mover.PausePoint = null;
        await Archive.ArchiveFileAsync(new ArchiveFileRequest(b.Path, lib, [b.Item.Id]), CancellationToken.None);
        Mover.PausePoint = CrashAt(MoverPoints.RestoreCopied);
        var jobB = (await Planner.EnqueueAsync(b.Item, ArchiveJob.KindRestore, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitUntilAsync(() => Inventory.GetByItem(b.Item.Id)?.Tier == StorageTier.Restoring && File.Exists(b.Path + ArchiveMover.PartSuffix), "the crash in RESTORING");
        await WaitUntilAsync(() => Mover.CurrentJobId.Equals(Guid.Empty), "the crashed job to be dropped");

        // LTS_DRAINING: killed right after the archive swap
        var c = movies[2];
        Mover.PausePoint = CrashAt(MoverPoints.ArchiveSwapped);
        var jobC = (await Planner.EnqueueAsync(c.Item, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitUntilAsync(() => Inventory.GetByItem(c.Item.Id)?.Tier == StorageTier.LtsDraining, "the crash in LTS_DRAINING");
        await WaitUntilAsync(() => Mover.CurrentJobId.Equals(Guid.Empty), "the crashed job to be dropped");
        Assert.True(File.Exists(c.Path)); // the old copy is still there: nobody drained it
        await Task.Delay(400);
        Assert.Equal(StorageTier.LtsDraining, Inventory.GetByItem(c.Item.Id)!.Tier); // and the (simulated dead) process drains nothing

        // STS_DRAINING: killed right after the restore swap
        var d = movies[3];
        Mover.PausePoint = null;
        var rowD = await Archive.ArchiveFileAsync(new ArchiveFileRequest(d.Path, lib, [d.Item.Id]), CancellationToken.None);
        Mover.PausePoint = CrashAt(MoverPoints.RestoreSwapped);
        var jobD = (await Planner.EnqueueAsync(d.Item, ArchiveJob.KindRestore, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitUntilAsync(() => Inventory.GetByItem(d.Item.Id)?.Tier == StorageTier.StsDraining, "the crash in STS_DRAINING");
        await WaitUntilAsync(() => Mover.CurrentJobId.Equals(Guid.Empty), "the crashed job to be dropped");
        Assert.True(File.Exists(rowD.LtsPath));

        // ---- restart: hold the requeued jobs at their start so the recovered states can be inspected
        var startedJobs = new List<Guid>();
        var release = new TaskCompletionSource();
        Mover.PausePoint = HoldStarts(startedJobs, release);
        await Mover.RecoverAsync(CancellationToken.None);

        Assert.Equal(StorageTier.Sts, Inventory.GetByItem(a.Item.Id)!.Tier); // ARCHIVING -> STS, partial copy gone, STS intact
        Assert.True(File.Exists(a.Path));
        Assert.False(File.Exists(partA));
        Assert.DoesNotContain(Directory.EnumerateFiles(_f.Lts, "*" + ArchiveMover.PartSuffix, SearchOption.AllDirectories), f => f.Contains("Crash ", StringComparison.Ordinal));

        Assert.Equal(StorageTier.Lts, Inventory.GetByItem(b.Item.Id)!.Tier); // RESTORING -> LTS, partial copy gone
        Assert.False(File.Exists(b.Path + ArchiveMover.PartSuffix));
        Assert.True(File.Exists(Inventory.GetByItem(b.Item.Id)!.LtsPath));

        Assert.Equal(StorageTier.Lts, Inventory.GetByItem(c.Item.Id)!.Tier); // LTS_DRAINING -> LTS, old STS copy deleted
        Assert.False(File.Exists(c.Path));
        Assert.Equal(Inventory.GetByItem(c.Item.Id)!.LtsPath, Library.GetItemById(c.Item.Id)!.Path);

        Assert.Equal(StorageTier.Sts, Inventory.GetByItem(d.Item.Id)!.Tier); // STS_DRAINING -> STS, restored copy kept
        Assert.True(File.Exists(d.Path));
        Assert.Equal(d.Path, Library.GetItemById(d.Item.Id)!.Path);
        Assert.True(!File.Exists(rowD.LtsPath) || (await Inventory.GetPendingLtsDeletesAsync(CancellationToken.None)).Any(r => r.LtsPath == rowD.LtsPath));

        // the interrupted jobs are queued again and finish when the mover is released
        await WaitUntilAsync(() => startedJobs.Contains(jobA.Id), "the requeued archive to start");
        Mover.PausePoint = null;
        release.SetResult();
        await WaitJobAsync(jobA.Id, ArchiveJob.Done);
        await WaitJobAsync(jobB.Id, ArchiveJob.Done);
        Assert.Equal(StorageTier.Lts, Inventory.GetByItem(a.Item.Id)!.Tier);
        await WaitUntilAsync(() => Inventory.GetByItem(b.Item.Id)!.Tier == StorageTier.Sts, "the restore to drain");
        Assert.Equal(Sha(a.Bytes), Sha(await File.ReadAllBytesAsync(Inventory.GetByItem(a.Item.Id)!.LtsPath)));
        Assert.Equal(Sha(b.Bytes), Sha(await File.ReadAllBytesAsync(b.Path)));
        Assert.True((await Store.GetAsync(jobC.Id))!.State is ArchiveJob.Running or ArchiveJob.Queued or ArchiveJob.Done);
        _ = jobD;
    }

    // ---------------------------------------------------------------- 11. jellyboost-grab

    [Fact]
    public async Task GrabDown_ArchiveStillCompletes_UnmonitorIsRetriedLater_AndRestoreRemonitors_FirstSnapshotOnly()
    {
        var (movie, path, _) = await MakeMovieAsync("mv-grab", "Grab Movie (2020)", 60_000, tmdb: "603", imdb: "tt0133093");
        _f.Grab.Down = true;

        var job = (await Planner.EnqueueAsync(movie, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitJobAsync(job.Id, ArchiveJob.Done);
        var skipped = GrabSnapshotJson.Deserialize(Inventory.GetByItem(movie.Id)!.ArrSnapshot)!;
        Assert.False(skipped.Captured);
        Assert.NotNull(skipped.Target); // the retry knows what to snapshot
        var target = _f.Grab.SnapshotTargets.First();
        Assert.Equal(603, target.TmdbId);
        Assert.Equal("movie", target.Kind);
        Assert.Equal(path, Assert.Single(target.Paths)); // the STS path, never LTS
        Assert.DoesNotContain(_f.Grab.Calls, c => c == "unmonitor");
        Assert.True(Inventory.IsArchivedItem(movie.Id)); // archive done despite jellyboost-grab being down

        // jellyboost-grab comes back: snapshot (still the original wanted state) then unmonitor
        var snapshotsAtArchive = _f.Grab.Calls.Count(c => c == "snapshot");
        _f.Grab.Down = false;
        await WaitUntilAsync(() => _f.Grab.Calls.Count(c => c == "unmonitor") == 1, "the unmonitor retry");
        // the call is recorded before the inventory saves it: wait for the saved snapshot too
        await WaitUntilAsync(() => GrabSnapshotJson.Deserialize(Inventory.GetByItem(movie.Id)!.ArrSnapshot)!.Unmonitored, "the unmonitored snapshot to be saved");
        var snap = GrabSnapshotJson.Deserialize(Inventory.GetByItem(movie.Id)!.ArrSnapshot)!;
        Assert.True(snap.Captured);
        Assert.True(snap.Unmonitored);
        Assert.Equal(1, _f.Grab.Calls.Count(c => c == "unmonitor"));

        // never re-snapshot over it, never unmonitor twice
        await Task.Delay(150);
        await Worker.MaintenanceAsync(CancellationToken.None);
        var snapshotsBefore = _f.Grab.Calls.Count(c => c == "snapshot");
        Assert.Equal(snapshotsAtArchive + 1, snapshotsBefore); // one retry of the skipped snapshot, then none
        Assert.Equal(1, _f.Grab.Calls.Count(c => c == "unmonitor"));

        // restore: wanted again after the swap, snapshot forgotten
        var restore = (await Planner.EnqueueAsync(movie, ArchiveJob.KindRestore, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitJobAsync(restore.Id, ArchiveJob.Done);
        await WaitUntilAsync(() => Inventory.GetByItem(movie.Id)!.Tier == StorageTier.Sts, "the restore to drain");
        Assert.Equal(1, _f.Grab.Calls.Count(c => c == "restore"));
        Assert.Null(Inventory.GetByItem(movie.Id)!.ArrSnapshot);
        Assert.Equal(snapshotsBefore, _f.Grab.Calls.Count(c => c == "snapshot"));
    }

    [Fact]
    public async Task Grab_SnapshotIsTakenBeforeTheSwap_AndEpisodesCarryTmdbAndSxxEyy()
    {
        var eps = await MakeSeasonAsync("tv-grab", "Grab Show", 2, 50_000);
        var series = Library.GetItemById(eps[0].SeriesId)!;
        series.SetProviderId(MetadataProvider.Tmdb, "81189");
        await series.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        string? stateAtSnapshot = null;
        _f.Grab.OnSnapshot = () => stateAtSnapshot = Inventory.GetByItem(eps[1].Id)?.Tier;

        var job = (await Planner.EnqueueAsync(Library.GetItemById(eps[1].Id)!, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitJobAsync(job.Id, ArchiveJob.Done);
        _f.Grab.OnSnapshot = null;

        Assert.Equal(StorageTier.Archiving, stateAtSnapshot); // still served from STS when jellyboost-grab is asked
        var target = Assert.Single(_f.Grab.SnapshotTargets);
        Assert.Equal("series", target.Kind);
        Assert.Equal(81189, target.TmdbId);
        Assert.Equal(new GrabEpisodeRef(1, 2), Assert.Single(target.Episodes));
        Assert.DoesNotContain(target.Paths, p => Inventory.IsArchivedPath(p));
        Assert.Equal(new[] { "snapshot", "unmonitor" }, _f.Grab.Calls.ToArray());
    }

    // ---------------------------------------------------------------- 12. prefetch

    [Fact]
    public async Task PlaybackOfAnArchivedEpisode_PrefetchesTheRestOfTheSeasonInOrder_SkippingTheOneBeingStreamed()
    {
        var eps = await MakeSeasonAsync("tv-prefetch", "Prefetch Show", 5, 40_000);
        var client = await ClientAsync();
        var lib = Path.GetDirectoryName(Path.GetDirectoryName(eps[0].Path))!;
        foreach (var ep in eps)
        {
            await Archive.ArchiveFileAsync(new ArchiveFileRequest(ep.Path, Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(ep.Path)))!, [ep.Id], ep.SeriesId, ep.SeasonId), CancellationToken.None);
        }

        _ = lib;
        var order = new List<string>();
        var held = new TaskCompletionSource();
        Mover.PausePoint = async (p, ct) =>
        {
            if (p.Name == MoverPoints.RestoreStart)
            {
                lock (order)
                {
                    order.Add(p.Job!.Title);
                }

                await held.Task.WaitAsync(ct);
            }
        };

        await PlayAsync(client, eps[1].Id); // episode 2 is played; 1 was watched earlier and is not part of the prefetch
        await WaitUntilAsync(async () => (await Store.ActiveAsync()).Count(j => j.Origin == ArchiveJob.OriginPrefetch) == 4, "the prefetch jobs to be queued");
        var jobs = (await Store.ActiveAsync()).OrderBy(j => j.SortOrder).ToList();
        Assert.Equal(new[] { eps[1].Id, eps[2].Id, eps[3].Id, eps[4].Id }, jobs.Select(j => j.ItemId));
        Assert.Equal(ArchiveJob.Paused, jobs.Single(j => j.ItemId.Equals(eps[1].Id)).State); // streamed right now: skipped
        Assert.All(jobs, j => Assert.Equal(ArchiveJob.PriorityPrefetch, j.Priority));
        Assert.DoesNotContain(jobs, j => j.ItemId.Equals(eps[0].Id));

        held.SetResult();
        await WaitUntilAsync(async () => (await Store.ListAsync(ArchiveJob.Done, 0, 200)).Jobs.Count(j => eps.Any(e => e.Id.Equals(j.ItemId)) && j.Kind == ArchiveJob.KindRestore) == 3, "the other three episodes to be restored");
        Assert.Equal(new[] { eps[2].Title, eps[3].Title, eps[4].Title }, order.Select(t => t));
        Assert.True(Inventory.GetByItem(eps[1].Id)!.ServedFromLts); // the streamed episode did not move
        Assert.Equal(ArchiveJob.Paused, (await Store.ActiveAsync()).Single().State);
        Assert.True(Inventory.GetByItem(eps[0].Id)!.ServedFromLts);

        await StopAsync(client, eps[1].Id);
        await WaitUntilAsync(() => Inventory.GetByItem(eps[1].Id)!.Tier is StorageTier.Sts or StorageTier.StsDraining, "the streamed episode to follow once playback stopped");
    }

    // ---------------------------------------------------------------- 13. deferred deletes

    [Fact]
    public async Task DeferredLtsDeletes_RunOnlyWhileTheDiskIsAwake()
    {
        await ClientAsync();
        _f.Options.LtsAwakeWindow = TimeSpan.FromMilliseconds(250);
        await Task.Delay(400); // let any recent LTS activity of earlier tests age out
        Assert.False(Mover.IsLtsAwake());

        var ghost = Fake(Path.Combine(_f.Lts, "ghosts", "ghost.mkv"), 2000);
        await Mover.DeleteOnLtsAsync([ghost], null, "replaced", 2000, CancellationToken.None);
        Assert.True(File.Exists(ghost), "a delete never spins the disk up");
        Assert.Contains(await Inventory.GetPendingLtsDeletesAsync(CancellationToken.None), r => r.LtsPath == ghost);

        await Worker.MaintenanceAsync(CancellationToken.None);
        Assert.True(File.Exists(ghost));
        Assert.Contains(await Inventory.GetPendingLtsDeletesAsync(CancellationToken.None), r => r.LtsPath == ghost);

        // a play (a reader on LTS) wakes the disk: the queue is processed
        using (Readers.Acquire(Path.Combine(_f.Lts, "something-else.mkv"), ArchiveReaderKind.Stream))
        {
            Assert.True(Mover.IsLtsAwake());
            await Worker.MaintenanceAsync(CancellationToken.None);
        }

        Assert.False(File.Exists(ghost));
        Assert.DoesNotContain(await Inventory.GetPendingLtsDeletesAsync(CancellationToken.None), r => r.LtsPath == ghost);

        // the daily window also counts as awake
        await Task.Delay(400);
        var ghost2 = Fake(Path.Combine(_f.Lts, "ghosts", "ghost2.mkv"), 2000);
        await Mover.DeleteOnLtsAsync([ghost2], null, "drained", 2000, CancellationToken.None);
        Assert.True(File.Exists(ghost2));
        var hour = DateTime.Now.Hour;
        _f.Options.LtsDeleteWindowStartHour = hour;
        _f.Options.LtsDeleteWindowEndHour = (hour + 1) % 24;
        Assert.True(Mover.IsLtsAwake());
        await Worker.MaintenanceAsync(CancellationToken.None);
        Assert.False(File.Exists(ghost2));

        // right after the disk was used, a delete runs at once
        _f.Options.LtsDeleteWindowStartHour = -1;
        _f.Options.LtsDeleteWindowEndHour = -1;
        var ghost3 = Fake(Path.Combine(_f.Lts, "ghosts", "ghost3.mkv"), 10);
        Readers.NoteLtsActivity();
        _f.Options.LtsAwakeWindow = TimeSpan.FromMinutes(5);
        await Mover.DeleteOnLtsAsync([ghost3], null, "drained", 10, CancellationToken.None);
        Assert.False(File.Exists(ghost3));
    }

    // ---------------------------------------------------------------- 14. admin API

    [Fact]
    public async Task AdminApi_RequiresElevation_AndBasicFlowsWork()
    {
        var movies = await MakeMoviesAsync("mv-api", [("Api One (2020)", 50_000), ("Api Two (2020)", 50_001)]);
        var admin = await ClientAsync();
        var anonymous = _f.CreateClient();

        // a normal user
        var name = "plain" + Guid.NewGuid().ToString("N")[..6];
        using (var create = await admin.PostAsJsonAsync("Users/New", new { Name = name, Password = "pw-" + name }))
        {
            Assert.True(create.IsSuccessStatusCode, await create.Content.ReadAsStringAsync());
        }

        using var login = new HttpRequestMessage(HttpMethod.Post, "Users/AuthenticateByName");
        login.Headers.TryAddWithoutValidation(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader);
        login.Content = JsonContent.Create(new { Username = name, Pw = "pw-" + name });
        using var loginResponse = await anonymous.SendAsync(login);
        var token = (await loginResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("AccessToken").GetString();
        var user = _f.CreateClient();
        user.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader + $", Token=\"{token}\"");

        var id = movies[0].Item.Id;
        foreach (var (method, url) in new[]
        {
            (HttpMethod.Get, "Jellyboost/Archive/Status"),
            (HttpMethod.Get, "Jellyboost/Archive/Jobs"),
            (HttpMethod.Get, "Jellyboost/Archive/Policy/Preview"),
            (HttpMethod.Post, "Jellyboost/Archive/Policy/Run"),
            (HttpMethod.Post, $"Jellyboost/Archive/Items/{id}/Archive"),
            (HttpMethod.Post, $"Jellyboost/Archive/Items/{id}/Restore"),
            (HttpMethod.Get, $"Jellyboost/Archive/Items/{id}/Tier"),
            (HttpMethod.Delete, $"Jellyboost/Archive/Jobs/{Guid.NewGuid()}"),
        })
        {
            using var asUser = await user.SendAsync(new HttpRequestMessage(method, url));
            Assert.Equal(HttpStatusCode.Forbidden, asUser.StatusCode);
            using var asAnonymous = await anonymous.SendAsync(new HttpRequestMessage(method, url));
            Assert.Equal(HttpStatusCode.Unauthorized, asAnonymous.StatusCode);
        }

        // status
        var status = await GetJsonAsync(admin, "Jellyboost/Archive/Status");
        Assert.True(status.GetProperty("Enabled").GetBoolean());
        Assert.True(status.GetProperty("Lts").GetProperty("TotalBytes").GetInt64() > 0);
        Assert.True(status.GetProperty("Sts").GetArrayLength() > 0);
        Assert.Equal(0, status.GetProperty("FileStates").GetProperty("ARCHIVING").GetInt32());
        Assert.True(status.GetProperty("FileStates").GetProperty("STS").GetInt32() >= 1); // never archived, so not in the inventory, still counted
        Assert.True(status.GetProperty("JobStates").TryGetProperty("queued", out _));

        // the dashboard asks for camelCase, like the rest of the Jellyfin API allows
        using (var camelRequest = new HttpRequestMessage(HttpMethod.Get, "Jellyboost/Archive/Status"))
        {
            camelRequest.Headers.Accept.ParseAdd("application/json; profile=\"CamelCase\"");
            using var camel = await admin.SendAsync(camelRequest);
            camel.EnsureSuccessStatusCode();
            using var camelJson = JsonDocument.Parse(await camel.Content.ReadAsStringAsync());
            Assert.True(camelJson.RootElement.GetProperty("enabled").GetBoolean());
        }

        // not found / unsupported
        using (var missing = await admin.PostAsync($"Jellyboost/Archive/Items/{Guid.NewGuid()}/Archive", null))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        using (var unsupported = await admin.PostAsync($"Jellyboost/Archive/Items/{Library.GetUserRootFolder().Id}/Archive", null))
        {
            Assert.Equal(HttpStatusCode.Conflict, unsupported.StatusCode);
        }

        using (var unsupportedTier = await admin.GetAsync($"Jellyboost/Archive/Items/{Library.GetUserRootFolder().Id}/Tier"))
        {
            Assert.Equal(HttpStatusCode.Conflict, unsupportedTier.StatusCode);
        }

        using (var badResolution = await admin.PostAsync($"Jellyboost/Archive/Items/{id}/Archive?resolution=maybe", null))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badResolution.StatusCode);
        }

        // jobs: one running (held), one queued and cancelled through the API
        using var gate = new Gate(Mover, MoverPoints.ArchiveStart);
        var first = await PostJsonAsync(admin, $"Jellyboost/Archive/Items/{id}/Archive");
        await gate.Reached;
        var second = await PostJsonAsync(admin, $"Jellyboost/Archive/Items/{movies[1].Item.Id}/Archive");
        var secondJob = second.GetProperty("Jobs")[0].GetProperty("Id").AsGuid();
        var running = await GetJsonAsync(admin, "Jellyboost/Archive/Jobs?state=running");
        Assert.Equal(1, running.GetProperty("TotalRecordCount").GetInt32());
        var live = await GetJsonAsync(admin, "Jellyboost/Archive/Status");
        Assert.Equal(first.GetProperty("Jobs")[0].GetProperty("Id").AsGuid(), live.GetProperty("CurrentJob").GetProperty("Id").AsGuid());
        var page = await GetJsonAsync(admin, "Jellyboost/Archive/Jobs?limit=1&startIndex=0");
        Assert.Equal(1, page.GetProperty("Items").GetArrayLength());
        Assert.True(page.GetProperty("TotalRecordCount").GetInt32() >= 2);

        using (var cancel = await admin.DeleteAsync($"Jellyboost/Archive/Jobs/{secondJob}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        }

        using (var again = await admin.DeleteAsync($"Jellyboost/Archive/Jobs/{secondJob}"))
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        }

        using (var unknown = await admin.DeleteAsync($"Jellyboost/Archive/Jobs/{Guid.NewGuid()}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        Assert.Equal(ArchiveJob.Cancelled, (await Store.GetAsync(secondJob))!.State);

        // cancelling the running job stops it and deletes the partial copy
        var firstJob = first.GetProperty("Jobs")[0].GetProperty("Id").AsGuid();
        using (var cancelRunning = await admin.DeleteAsync($"Jellyboost/Archive/Jobs/{firstJob}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, cancelRunning.StatusCode);
        }

        await WaitUntilAsync(() => Mover.CurrentJobId.Equals(Guid.Empty), "the cancelled job to stop");
        Assert.Equal(StorageTier.Sts, Inventory.GetByItem(id)?.Tier ?? StorageTier.Sts);
        Assert.True(File.Exists(movies[0].Path));
    }

    [Fact]
    public async Task TierEndpoint_ReportsEachFileOfASeries_MixedWhenPartlyArchived()
    {
        var eps = await MakeSeasonAsync("tv-tier", "Tier Show", 3, 30_000);
        var admin = await ClientAsync();
        await Archive.ArchiveFileAsync(new ArchiveFileRequest(eps[0].Path, Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(eps[0].Path)))!, [eps[0].Id], eps[0].SeriesId, eps[0].SeasonId), CancellationToken.None);

        var tier = await GetJsonAsync(admin, $"Jellyboost/Archive/Items/{eps[0].SeriesId}/Tier");
        Assert.Equal("MIXED", tier.GetProperty("Summary").GetString());
        var files = tier.GetProperty("Files").EnumerateArray().ToDictionary(f => f.GetProperty("ItemId").AsGuid(), f => f.GetProperty("Tier").GetString());
        Assert.Equal(3, files.Count);
        Assert.Equal("LTS", files[eps[0].Id]);
        Assert.Equal("STS", files[eps[1].Id]);
        var season = await GetJsonAsync(admin, $"Jellyboost/Archive/Items/{eps[0].SeasonId}/Tier");
        Assert.Equal(3, season.GetProperty("Files").GetArrayLength());
        var episode = await GetJsonAsync(admin, $"Jellyboost/Archive/Items/{eps[0].Id}/Tier");
        Assert.Equal("LTS", episode.GetProperty("Summary").GetString());
    }

    // ---------------------------------------------------------------- 15. scans

    [Fact]
    public async Task ScanDuringAndAfterMoves_KeepsEverything_AndNeverTouchesLts()
    {
        var eps = await MakeSeasonAsync("tv-scan", "Scan Show", 3, 60_000);
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        await PostAsync(client, $"UserPlayedItems/{eps[0].Id}?userId={userId}");
        var before = await EndpointsAsync(client, userId, eps[0].SeriesId);

        // a move in progress (partial copy on LTS), then a scan
        using var gate = new Gate(Mover, MoverPoints.ArchiveCopying);
        var season = Library.GetItemById(eps[0].SeasonId)!;
        await Planner.EnqueueAsync(season, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None);
        await gate.Reached;
        _f.Log.Reset();
        await ScanAsync();
        Assert.True(_f.Log.LtsHits.Count == 0, "LTS hits while a move is in progress:\n" + string.Join("\n", _f.Log.LtsHits.Distinct()));
        foreach (var ep in eps)
        {
            Assert.NotNull(Library.GetItemById(ep.Id));
        }

        gate.Release();
        await WaitUntilAsync(async () => (await Store.ListAsync(ArchiveJob.Done, 0, 200)).Jobs.Count(j => eps.Any(e => e.Id.Equals(j.ItemId))) >= 3, "the season to be archived");
        await WaitUntilAsync(() => eps.All(e => Inventory.GetByItem(e.Id)!.Tier == StorageTier.Lts), "the drains");

        // the season folder is emptied: the marker keeps it, and everything renders as before
        var seasonDir = Path.GetDirectoryName(eps[0].Path)!;
        Assert.Equal(ArchiveService.MarkerFileName, Assert.Single(Directory.GetFileSystemEntries(seasonDir).Select(e => Path.GetFileName(e))));
        _f.Log.Reset();
        using var atime = new AtimeWatch(eps.Select(e => Inventory.GetByItem(e.Id)!.LtsPath).ToArray(), _f.Lts);
        await ScanAsync();
        var scanHits = _f.Log.LtsHits;
        Assert.True(scanHits.Count == 0, "LTS hits during the scan:\n" + string.Join("\n", scanHits.Distinct()));
        Assert.True(_f.Log.ArchiveProbes.Count == 0, "ffprobe was asked about archived files: " + string.Join(", ", _f.Log.ArchiveProbes));
        atime.AssertUntouched();
        foreach (var ep in eps)
        {
            Assert.Equal(Inventory.GetByItem(ep.Id)!.LtsPath, Library.GetItemById(ep.Id)!.Path);
        }

        Assert.Equal(before["NextUp"], (await EndpointsAsync(client, userId, eps[0].SeriesId))["NextUp"]);
    }

    // ---------------------------------------------------------------- 16. waiting for readers, merge, conflicts, alternates, throttle, prewarm

    [Fact]
    public async Task ArchiveRequestedWhileAReaderHoldsTheFile_WaitsUntilTheReaderEnds()
    {
        var (movie, path, _) = await MakeMovieAsync("mv-wait", "Reader Wait (2020)", 60_000);
        var reader = Readers.Acquire(path, ArchiveReaderKind.Download);
        var job = (await Planner.EnqueueAsync(movie, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await Task.Delay(600);
        var waiting = (await Store.GetAsync(job.Id))!;
        Assert.Equal(ArchiveJob.Queued, waiting.State);
        Assert.True(File.Exists(path));
        Assert.Null(Inventory.GetByItem(movie.Id));

        reader.Dispose();
        await WaitJobAsync(job.Id, ArchiveJob.Done);
        Assert.Equal(StorageTier.Lts, Inventory.GetByItem(movie.Id)!.Tier);
    }

    [Fact]
    public async Task PolicyArchive_MeetingAReader_IsCancelledWithTheRestOfItsGroup()
    {
        var eps = await MakeSeasonAsync("tv-policy-reader", "Policy Reader Show", 3, 30_000);
        var (blocker, _, _) = await MakeMovieAsync("mv-policy-blocker", "Policy Blocker (2020)", 30_000);
        var reader = Readers.Acquire(eps[1].Path, ArchiveReaderKind.Stream);

        // the mover is busy while the whole season is queued, so the three jobs meet the reader together
        using var gate = new Gate(Mover, MoverPoints.ArchiveStart);
        await Planner.EnqueueAsync(blocker, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None);
        await gate.Reached;
        await Planner.EnqueueAsync(Library.GetItemById(eps[0].SeasonId)!, ArchiveJob.KindArchive, ArchiveJob.OriginPolicy, null, null, CancellationToken.None);
        gate.Release();

        await WaitUntilAsync(async () => (await Store.ListAsync(ArchiveJob.Cancelled, 0, 200)).Jobs.Count(j => eps.Any(e => e.Id.Equals(j.ItemId))) == 3, "the policy jobs to be cancelled");
        reader.Dispose();
        Assert.All(eps, e => Assert.False(Inventory.IsArchivedItem(e.Id)));
        Assert.All(eps, e => Assert.True(File.Exists(e.Path)));
    }

    [Fact]
    public async Task AlternateVersions_AlwaysMoveTogetherWithTheirPrimary()
    {
        var root = await AddLibraryAsync("mv-alt", CollectionTypeOptions.movies, "Movie");
        var first = Fake(Path.Combine(root, "Alt Mover (2020)", "Alt Mover (2020) - 1080p.mkv"), 41_001);
        var second = Fake(Path.Combine(root, "Alt Mover (2020)", "Alt Mover (2020) - 720p.mkv"), 41_002);
        await ScanAsync();
        var primary = Assert.IsType<Movie>(Library.FindByPath(first, false));
        var alternate = Assert.IsAssignableFrom<Video>(Library.GetItemById(Assert.Single(Library.GetLocalAlternateVersionIds(primary))));
        await SeedStreamsAsync(primary);
        await SeedStreamsAsync(alternate);
        var client = await ClientAsync();

        var queued = await PostJsonAsync(client, $"Jellyboost/Archive/Items/{primary.Id}/Archive");
        Assert.Equal(2, queued.GetProperty("Files").GetInt32());
        Assert.Equal(2, queued.GetProperty("Queued").GetInt32());
        await WaitUntilAsync(() => Inventory.GetByItem(primary.Id)?.Tier == StorageTier.Lts && Inventory.GetByItem(alternate.Id)?.Tier == StorageTier.Lts, "both versions to be archived");
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));

        // asking for the alternate expands to the whole group as well
        var restore = await PostJsonAsync(client, $"Jellyboost/Archive/Items/{alternate.Id}/Restore");
        Assert.Equal(2, restore.GetProperty("Files").GetInt32());
        await WaitUntilAsync(() => Inventory.GetByItem(primary.Id)?.Tier == StorageTier.Sts && Inventory.GetByItem(alternate.Id)?.Tier == StorageTier.Sts, "both versions to be restored");
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
    }

    [Fact]
    public async Task RestoreMergesIntoAFolderThatGainedFiles_AndDestinationConflictsFollowTheJobsRules()
    {
        var eps = await MakeSeasonAsync("tv-merge", "Merge Show", 2, 33_000);
        var libRoot = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(eps[0].Path)))!;
        var client = await ClientAsync();
        foreach (var e in eps)
        {
            await Archive.ArchiveFileAsync(new ArchiveFileRequest(e.Path, libRoot, [e.Id], e.SeriesId, e.SeasonId), CancellationToken.None);
        }

        // jellyboost-grab imported a new episode while the others were archived
        var seasonDir = Path.GetDirectoryName(eps[0].Path)!;
        var added = Fake(Path.Combine(seasonDir, "Merge Show S01E03.mkv"), 33_010);
        var addedBytes = await File.ReadAllBytesAsync(added);

        var job = (await Planner.EnqueueAsync(Library.GetItemById(eps[0].Id)!, ArchiveJob.KindRestore, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitJobAsync(job.Id, ArchiveJob.Done);
        Assert.True(File.Exists(eps[0].Path));
        Assert.Equal(addedBytes, await File.ReadAllBytesAsync(added)); // untouched
        await ScanAsync(); // the new episode is picked up as usual; give it streams so later scans of this shared server do not probe it again
        await SeedStreamsAsync(Assert.IsType<Episode>(Library.FindByPath(added, false)));
        Assert.Equal(eps[0].Path, Library.GetItemById(eps[0].Id)!.Path);

        // a different file already sits where the second episode must go
        var rowTwo = Inventory.GetByItem(eps[1].Id)!;
        var ltsBytes = await File.ReadAllBytesAsync(rowTwo.LtsPath);
        var squatter = new byte[ltsBytes.Length];
        new Random(7).NextBytes(squatter);
        await File.WriteAllBytesAsync(eps[1].Path, squatter);

        var conflicted = (await Planner.EnqueueAsync(Library.GetItemById(eps[1].Id)!, ArchiveJob.KindRestore, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitJobAsync(conflicted.Id, ArchiveJob.Failed);
        var failed = (await Store.GetAsync(conflicted.Id))!;
        Assert.True(failed.Conflict);
        Assert.Contains("Destination already exists", failed.LastError, StringComparison.Ordinal);
        Assert.Equal(StorageTier.Lts, Inventory.GetByItem(eps[1].Id)!.Tier);
        Assert.Equal(squatter, await File.ReadAllBytesAsync(eps[1].Path));

        // an admin picks keep-destination: the existing file is kept, the archived copy is dropped
        var kept = await PostJsonAsync(client, $"Jellyboost/Archive/Items/{eps[1].Id}/Restore?resolution=keep-destination");
        await WaitJobAsync(kept.GetProperty("Jobs")[0].GetProperty("Id").AsGuid(), ArchiveJob.Done);
        await WaitUntilAsync(() => Inventory.GetByItem(eps[1].Id)!.Tier == StorageTier.Sts, "the drain");
        Assert.Equal(squatter, await File.ReadAllBytesAsync(eps[1].Path));
        Assert.False(File.Exists(rowTwo.LtsPath));

        // and keep-source on a second conflict: the archived bytes replace the existing file
        var row3 = await Archive.ArchiveFileAsync(new ArchiveFileRequest(eps[0].Path, libRoot, [eps[0].Id], eps[0].SeriesId, eps[0].SeasonId), CancellationToken.None);
        var archivedBytes = await File.ReadAllBytesAsync(row3.LtsPath);
        await File.WriteAllBytesAsync(eps[0].Path, squatter.Take(500).ToArray());
        var c2 = (await Planner.EnqueueAsync(Library.GetItemById(eps[0].Id)!, ArchiveJob.KindRestore, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitJobAsync(c2.Id, ArchiveJob.Failed);
        var replaced = await PostJsonAsync(client, $"Jellyboost/Archive/Items/{eps[0].Id}/Restore?resolution=keep-source");
        await WaitJobAsync(replaced.GetProperty("Jobs")[0].GetProperty("Id").AsGuid(), ArchiveJob.Done);
        Assert.Equal(archivedBytes, await File.ReadAllBytesAsync(eps[0].Path));
    }

    [Fact]
    public async Task Throttle_CapsTheMoverWhileAnyReaderIsActive_AndRunsFullSpeedOtherwise()
    {
        var movies = await MakeMoviesAsync("mv-throttle", [("Throttled (2020)", 384 * 1024), ("Unthrottled (2020)", (384 * 1024) + 1)]);
        _f.Options.ThrottleWhileStreamingBytesPerSecond = 256 * 1024;

        var sawThrottle = false;
        var reader = Readers.Acquire(Path.Combine(_f.Sts, "somebody-elses-stream.mkv"), ArchiveReaderKind.Stream);
        var slow = (await Planner.EnqueueAsync(movies[0].Item, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        var poller = Task.Run(async () =>
        {
            while (!sawThrottle && (await Store.GetAsync(slow.Id))!.State is not (ArchiveJob.Done or ArchiveJob.Failed))
            {
                sawThrottle |= Mover.Throttled;
                await Task.Delay(50);
            }
        });
        await WaitJobAsync(slow.Id, ArchiveJob.Done);
        await poller;
        reader.Dispose();
        var slowJob = (await Store.GetAsync(slow.Id))!;
        var slowSeconds = (slowJob.FinishedAt!.Value - slowJob.StartedAt!.Value).TotalSeconds;
        Assert.True(sawThrottle, "Status reports the mover as throttled");
        Assert.True(slowSeconds >= 2.0, $"copy + verify of 768 KB at 256 KB/s took {slowSeconds:0.0}s");

        var fast = (await Planner.EnqueueAsync(movies[1].Item, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None)).Single().Job!;
        await WaitJobAsync(fast.Id, ArchiveJob.Done);
        var fastJob = (await Store.GetAsync(fast.Id))!;
        var fastSeconds = (fastJob.FinishedAt!.Value - fastJob.StartedAt!.Value).TotalSeconds;
        Assert.True(fastSeconds < slowSeconds / 2, $"unthrottled took {fastSeconds:0.0}s");
        Assert.False(Mover.Throttled);
    }

    [Fact]
    public async Task OpeningDetailsOfArchivedItems_PrewarmsTheNextEpisode_Debounced()
    {
        var eps = await MakeSeasonAsync("tv-prewarm", "Prewarm Show", 3, 100_000);
        var movie = (await MakeMovieAsync("mv-prewarm", "Prewarm Movie (2020)", 100_000)).Movie;
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var libTv = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(eps[0].Path)))!;
        var rows = new List<StorageTier>();
        foreach (var e in eps.Skip(1))
        {
            rows.Add(await Archive.ArchiveFileAsync(new ArchiveFileRequest(e.Path, libTv, [e.Id], e.SeriesId, e.SeasonId), CancellationToken.None));
        }

        var movieRow = await Archive.ArchiveFileAsync(new ArchiveFileRequest(movie.Path, Path.GetDirectoryName(Path.GetDirectoryName(movie.Path))!, [movie.Id]), CancellationToken.None);
        await PostAsync(client, $"UserPlayedItems/{eps[0].Id}?userId={userId}"); // the next unplayed one is episode 2
        _f.Options.PrewarmBytes = 64 * 1024;

        _f.Options.LtsAwakeWindow = TimeSpan.FromMilliseconds(100);
        await Task.Delay(300);
        using var atime = new AtimeWatch(rows[0].LtsPath, _f.Lts);
        _ = await GetAsync(client, $"Users/{userId}/Items/{eps[0].SeriesId}"); // series details: no disk access of its own...
        await WaitUntilAsync(() => Triggers.Prewarmed.Contains(rows[0].LtsPath), "the series prewarm of the next unplayed episode");
        Assert.DoesNotContain(rows[1].LtsPath, Triggers.Prewarmed); // only the one they will press
        Assert.ThrowsAny<Exception>(atime.AssertUntouched); // ...but the prewarm did read the file

        var count = Triggers.Prewarmed.Count;
        _ = await GetAsync(client, $"Users/{userId}/Items/{eps[0].SeasonId}");
        _ = await GetAsync(client, $"Users/{userId}/Items/{eps[1].Id}");
        await Task.Delay(400);
        Assert.Equal(count, Triggers.Prewarmed.Count); // debounced per file

        _ = await GetAsync(client, $"Users/{userId}/Items/{movie.Id}");
        await WaitUntilAsync(() => Triggers.Prewarmed.Contains(movieRow.LtsPath), "the movie prewarm");

        // an item on STS wakes nothing
        var before = Triggers.Prewarmed.Count;
        _ = await GetAsync(client, $"Users/{userId}/Items/{eps[0].Id}");
        await Task.Delay(300);
        Assert.Equal(before, Triggers.Prewarmed.Count);
    }

    // ---------------------------------------------------------------- 17. readers

    [Fact]
    public async Task ReaderRegistry_CountsDownloadsExtractionsAndTranscodeOwners_AndTheSweepDropsLeaks()
    {
        var (movie, path, bytes) = await MakeMovieAsync("mv-readers", "Readers (2020)", 3 * 1024 * 1024);
        var client = await ClientAsync();
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(path, Path.GetDirectoryName(Path.GetDirectoryName(path))!, [movie.Id]), CancellationToken.None);

        // a download counts for as long as the response is written
        using (var download = await client.GetAsync($"Items/{movie.Id}/Download", HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            await WaitUntilAsync(() => Readers.Count(row.LtsPath) == 1, "the download to count as a reader");
            Assert.Contains(Readers.Snapshot(), r => r.Path == row.LtsPath && r.Kind == ArchiveReaderKind.Download);
        }

        await WaitUntilAsync(() => Readers.Count(row.LtsPath) == 0, "the download to end");

        // subtitle/attachment extraction: a timed lease taken when the media source path is resolved
        var source = new MediaBrowser.Model.Dto.MediaSourceInfo { Id = movie.Id.ToString("N"), Path = "a-stale-path" };
        ArchivePaths.Resolve(source);
        Assert.Equal(row.LtsPath, source.Path);
        Assert.Equal(1, Readers.Count(row.LtsPath));
        Assert.Contains(Readers.Snapshot(), r => r.Path == row.LtsPath && r.Kind == ArchiveReaderKind.Extraction);

        // a transcode job (owner object) holds the file until it is released; releasing twice is harmless
        var job = new object();
        ArchiveGate.TrackOwner(job, row.LtsPath);
        Assert.Equal(2, Readers.Count(row.LtsPath));
        ArchiveGate.ReleaseOwner(job);
        ArchiveGate.ReleaseOwner(job);
        Assert.Equal(1, Readers.Count(row.LtsPath));

        // leak sweep: a transcode reader nobody explains is dropped; one a session accounts for is kept
        _f.Options.ReaderLeakAge = TimeSpan.FromMilliseconds(50);
        var leaked = new object();
        ArchiveGate.TrackOwner(leaked, row.LtsPath);
        await WaitUntilAsync(() => Readers.Count(row.LtsPath) == 1, "the sweep (it runs in the maintenance loop) to drop the leaked transcode reader"); // only the extraction lease is left

        await PlayAsync(client, movie.Id);
        ArchiveGate.TrackOwner(leaked, row.LtsPath);
        await Task.Delay(120);
        Assert.Equal(0, Worker.SweepLeakedReaders());
        Assert.Equal(2, Readers.Count(row.LtsPath));
        ArchiveGate.ReleaseOwner(leaked);
        await StopAsync(client, movie.Id);
        Assert.Equal(bytes.Length, new FileInfo(row.LtsPath).Length);
        EndLeases(row.LtsPath);
    }

    // ================================================================ helpers

    /// <summary>
    /// Ends the readers left on a path, the extraction lease above among them (2 minutes, with no end hook): the tests of the
    /// class that run after this one need an idle LTS, and xunit v3 may run them within those 2 minutes.
    /// </summary>
    private void EndLeases(string path)
    {
        var byPath = (System.Collections.IDictionary)typeof(FileReaderRegistry)
            .GetField("_byPath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(Readers)!;
        if (byPath[path] is System.Collections.IEnumerable leases)
        {
            foreach (var lease in leases.Cast<IDisposable>().ToList())
            {
                lease.Dispose();
            }
        }

        Assert.Equal(0, Readers.Count(path));
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private async Task<(Movie Movie, string Path, byte[] Bytes)> MakeMovieAsync(string library, string title, int size, bool withSubtitle = false, string? tmdb = null, string? imdb = null)
    {
        var movies = await MakeMoviesAsync(library, [(title, size)], withSubtitle, tmdb, imdb);
        return (movies[0].Item, movies[0].Path, movies[0].Bytes);
    }

    private async Task<List<MovieRef>> MakeMoviesAsync(string library, (string Title, int Size)[] specs, bool withSubtitle = false, string? tmdb = null, string? imdb = null)
    {
        var root = await AddLibraryAsync(library, CollectionTypeOptions.movies, "Movie");
        foreach (var (title, size) in specs)
        {
            var file = Fake(Path.Combine(root, title, title + ".mkv"), size);
            if (withSubtitle)
            {
                await File.WriteAllTextAsync(Path.Combine(root, title, title + ".en.srt"), "1\n00:00:01,000 --> 00:00:02,000\nHello from " + title + "\n\n");
            }
        }

        await ScanAsync();
        var list = new List<MovieRef>();
        foreach (var (title, _) in specs)
        {
            var path = Path.Combine(root, title, title + ".mkv");
            var movie = Assert.IsType<Movie>(Library.FindByPath(path, false));
            if (withSubtitle)
            {
                // the library knows the sidecar, so a scan of the restored file finds nothing new to probe
                var srt = Path.ChangeExtension(path, ".en.srt");
                await SeedStreamsAsync(movie, new MediaStream { Index = 2, Type = MediaStreamType.Subtitle, Codec = "srt", IsExternal = true, Language = "eng", Path = srt });
                movie.SubtitleFiles = [srt];
                await movie.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, CancellationToken.None);
            }
            else
            {
                await SeedStreamsAsync(movie);
            }

            if (tmdb is not null)
            {
                movie.SetProviderId(MetadataProvider.Tmdb, tmdb);
                movie.SetProviderId(MetadataProvider.Imdb, imdb!);
                await movie.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
            }

            list.Add(new MovieRef(movie, path, await File.ReadAllBytesAsync(path)));
        }

        return list;
    }

    private async Task<List<Ep>> MakeSeasonAsync(string library, string show, int episodes, int size)
    {
        var root = await AddLibraryAsync(library, CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
        var paths = Enumerable.Range(1, episodes).Select(e => Fake(Path.Combine(root, show, "Season 01", $"{show} S01E{e:00}.mkv"), size + e)).ToArray();
        await ScanAsync();
        var list = new List<Ep>();
        foreach (var path in paths)
        {
            var ep = Assert.IsType<Episode>(Library.FindByPath(path, false));
            await SeedStreamsAsync(ep);
            list.Add(new Ep(ep.Id, ep.SeasonId, ep.SeriesId, path, ep.Title()));
        }

        return list;
    }

    private async Task WaitJobAsync(Guid id, string state)
    {
        await WaitUntilAsync(async () => (await Store.GetAsync(id))!.State == state, $"job {id} to be {state}");
    }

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

        var jobs = string.Join("\n", (await Store.ListAsync(null, 0, 20)).Jobs.Select(j => $"  {j.Kind} {j.Title} {j.State} {j.Origin} attempts={j.Attempts} error={j.LastError}"));
        Assert.Fail("Timed out waiting for " + what + "\njobs:\n" + jobs);
    }

    private static Func<MoverPoint, CancellationToken, Task> HoldStarts(List<Guid> started, TaskCompletionSource release) => (p, ct) =>
    {
        if (p.Name is MoverPoints.ArchiveStart or MoverPoints.RestoreStart && p.Job is not null)
        {
            lock (started)
            {
                started.Add(p.Job.Id);
            }

            return release.Task.WaitAsync(ct);
        }

        return Task.CompletedTask;
    };

    private async Task PlayAsync(HttpClient client, Guid itemId)
    {
        using var response = await client.PostAsync("Sessions/Playing", PlaybackBody(itemId));
        Assert.True(response.IsSuccessStatusCode, "Sessions/Playing -> " + response.StatusCode + " " + await response.Content.ReadAsStringAsync());
    }

    private async Task StopAsync(HttpClient client, Guid itemId)
    {
        using var response = await client.PostAsync("Sessions/Playing/Stopped", PlaybackBody(itemId));
        Assert.True(response.IsSuccessStatusCode, "Sessions/Playing/Stopped -> " + response.StatusCode);
    }

    private static StringContent PlaybackBody(Guid itemId)
        => new(JsonSerializer.Serialize(new { ItemId = itemId, MediaSourceId = itemId.ToString("N"), PlaySessionId = "play-" + itemId.ToString("N"), PositionTicks = 0, CanSeek = true }), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> PostJsonAsync(HttpClient client, string url)
    {
        using var response = await client.PostAsync(url, null);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, url + " -> " + response.StatusCode + " " + body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
        => JsonDocument.Parse(await GetAsync(client, url)).RootElement.Clone();

    /// <summary>Pauses the mover at one point until released; releasing (or cancelling the job) lets it go on.</summary>
    private sealed class Gate : IDisposable
    {
        private readonly ArchiveMover _mover;
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Gate(ArchiveMover mover, string point, Func<MoverPoint, bool>? filter = null)
        {
            _mover = mover;
            mover.PausePoint = async (p, ct) =>
            {
                if (p.Name == point && (filter?.Invoke(p) ?? true))
                {
                    _reached.TrySetResult();
                    await _release.Task.WaitAsync(ct);
                }
            };
        }

        public Task Reached => _reached.Task.WaitAsync(Timeout);

        public void Release() => _release.TrySetResult();

        public void Dispose()
        {
            _release.TrySetResult();
            _mover.PausePoint = null;
        }
    }
}

/// <summary>A movie and its STS file.</summary>
internal sealed record MovieRef(Movie Item, string Path, byte[] Bytes);

/// <summary>An episode as it was on STS (the library item's own Path changes when it moves).</summary>
internal sealed record Ep(Guid Id, Guid SeasonId, Guid SeriesId, string Path, string Title);

internal static class EpisodeTitleExtensions
{
    /// <summary>Jellyfin writes ids without dashes, which GetGuid() does not read.</summary>
    public static Guid AsGuid(this JsonElement e) => Guid.Parse(e.GetString()!);

    public static string Title(this Episode e) => $"{e.SeriesName} S{e.ParentIndexNumber:00}E{e.IndexNumber:00} {e.Name}".Trim();
}
