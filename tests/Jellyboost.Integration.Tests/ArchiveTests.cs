using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Archive;
using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using Jellyfin.Server.Integration.Tests;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>
/// Phase 2 spike: an archived item stays a normal library item (same id, user data, images, streams) while its media file
/// lives on LTS, a directory that is never a library path. See the tests for what each hook has to guarantee.
/// </summary>
[Collection("Archive")]
public sealed class ArchiveTests : ArchiveTestBase, IClassFixture<ArchiveFactory>
{
    public ArchiveTests(ArchiveFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
    }

    // ---------------------------------------------------------------- instrumentation sanity

    [Fact]
    public async Task Instrumentation_SeesFileSystemCallsAndPlainReadsOnLts()
    {
        await ClientAsync();
        var path = Fake(Path.Combine(_f.Lts, "sanity", "probe.bin"), 128);
        using var watch = new AtimeWatch(path, _f.Lts);
        _f.Log.Reset();

        _ = _f.Services.GetRequiredService<MediaBrowser.Model.IO.IFileSystem>().FileExists(path);
        Assert.Single(_f.Log.LtsHits);

        await Task.Delay(50); // atime has the resolution of the kernel tick: a read in the same tick as the first stat would not show
        await File.ReadAllBytesAsync(path); // System.IO, invisible to IFileSystem
        var ex = Assert.ThrowsAny<Exception>(watch.AssertUntouched);
        _out.WriteLine("atime watch fired on a plain read: " + ex.GetType().Name + " changes=" + watch.Changes);
    }

    // ---------------------------------------------------------------- 1. movie

    [Fact]
    public async Task Movie_MovedToLts_SurvivesFullScan_WithoutTouchingLts()
    {
        var lib = await AddLibraryAsync("movies-1", CollectionTypeOptions.movies, "Movie");
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var file = Fake(Path.Combine(lib, "Archived Movie (2020)", "Archived Movie (2020).mkv"), 4096);
        var subtitle = Fake(Path.Combine(lib, "Archived Movie (2020)", "Archived Movie (2020).en.srt"), 64);
        await ScanAsync();

        var movie = (Video)Library.FindByPath(file, false)!;
        Assert.NotNull(movie);
        Assert.True(_f.Log.Probes > 0, "sanity: the first scan did try to probe the fake file (ffprobe is absent, so it fails)");
        var id = movie.Id;
        await SeedStreamsAsync(movie);
        var imagePath = await SeedImageAsync(movie, "movie");
        await PostAsync(client, $"UserPlayedItems/{id}?userId={userId}");
        await PostAsync(client, $"UserFavoriteItems/{id}?userId={userId}");
        var before = await SnapshotAsync(client, userId, id);
        Assert.True(before.Played);
        Assert.True(before.Favorite);
        Assert.Equal(2, before.Streams);
        var bytes = await File.ReadAllBytesAsync(file);

        // archive: files move, row written, item path updated (no rescan)
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [id]), CancellationToken.None);
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(subtitle));
        Assert.True(File.Exists(row.LtsPath));
        Assert.True(File.Exists(Path.ChangeExtension(row.LtsPath, ".en.srt")));
        Assert.Equal(row.LtsPath, Library.GetItemById(id)!.Path);
        Assert.StartsWith(_f.Lts, row.LtsPath, StringComparison.Ordinal);
        Assert.True(Inventory.IsArchivedItem(id));

        // full scan with the LTS watched
        using var atime = new AtimeWatch(row.LtsPath, _f.Lts);
        _f.Log.Reset();
        await ScanAsync();
        var scanHits = _f.Log.LtsHits;

        var after = await SnapshotAsync(client, userId, id);
        Assert.Equal(id, Library.FindByPath(row.LtsPath, false)?.Id);
        Assert.Equal(before.With(path: row.LtsPath), after);
        Assert.Equal(0, _f.Log.Probes);
        Assert.True(scanHits.Count == 0, "LTS hits during scan:\n" + string.Join("\n", scanHits.Distinct()));
        atime.AssertUntouched();
        Assert.True(File.Exists(imagePath));
        _out.WriteLine($"movie scan: LTS IFileSystem hits={scanHits.Count}, probes={_f.Log.Probes}, atime changes={atime.Changes}");
        Assert.Equal(bytes, await File.ReadAllBytesAsync(row.LtsPath));
    }

    [Fact]
    public async Task Control_WithoutHooks_ScanRemovesTheMovedItem()
    {
        var lib = await AddLibraryAsync("movies-control", CollectionTypeOptions.movies, "Movie");
        var file = Fake(Path.Combine(lib, "Control Movie (2019)", "Control Movie (2019).mkv"), 1024);
        await ScanAsync();
        var id = Library.FindByPath(file, false)!.Id;
        await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [id]), CancellationToken.None);

        var saved = ArchiveGate.Current;
        ArchiveGate.Current = NullArchiveInventory.Instance;
        try
        {
            await ScanAsync();
        }
        finally
        {
            ArchiveGate.Current = saved;
        }

        Assert.Null(Library.GetItemById(id)); // the hook is what keeps it
    }

    // ---------------------------------------------------------------- 2. series with two seasons

    [Fact]
    public async Task Series_ArchivedSeasonAndEpisode_KeepEverythingAndEndpointsAreIdentical()
    {
        var sw = await SetupSeriesAsync("series-2", "Spike Show");
        var client = sw.Client;

        // before: every endpoint the series page uses
        var beforeEndpoints = await EndpointsAsync(client, sw.UserId, sw.SeriesId);
        var beforeItems = new Dictionary<Guid, ItemSnapshot>();
        foreach (var id in sw.All)
        {
            beforeItems[id] = await SnapshotAsync(client, sw.UserId, id);
        }

        // archive all of season 1 and episode 2 of season 2
        var archived = new List<StorageTier>();
        foreach (var ep in sw.Season1.Concat([sw.S2E2]))
        {
            archived.Add(await Archive.ArchiveFileAsync(new ArchiveFileRequest(ep.Path, sw.Root, [ep.Id], sw.SeriesId, ep.SeasonId), CancellationToken.None));
        }

        var season1Dir = Path.GetDirectoryName(sw.Season1[0].Path)!;
        Assert.Equal(ArchiveService.MarkerFileName, Assert.Single(Directory.GetFileSystemEntries(season1Dir).Select(e => Path.GetFileName(e))));

        using var atime = new AtimeWatch(archived.Select(a => a.LtsPath).ToArray(), _f.Lts);
        _f.Log.Reset();
        await ScanAsync();
        var afterEndpoints = await EndpointsAsync(client, sw.UserId, sw.SeriesId);

        Assert.True(_f.Log.LtsHits.Count == 0, "LTS hits:\n" + string.Join("\n", _f.Log.LtsHits.Distinct()));
        Assert.Equal(0, _f.Log.Probes);
        atime.AssertUntouched();
        foreach (var (name, json) in beforeEndpoints)
        {
            Assert.Equal(json, afterEndpoints[name]);
        }

        foreach (var id in sw.All)
        {
            var item = Library.GetItemById(id);
            Assert.NotNull(item); // same ItemId, not removed
            Assert.Equal(LocationType.FileSystem, item.LocationType);
            Assert.False(item.IsVirtualItem);
            var after = await SnapshotAsync(client, sw.UserId, id);
            // an archived item must not even be refreshed; the STS-resident series/seasons/episodes legitimately are
            var expected = beforeItems[id].With(path: after.Path);
            Assert.Equal(Inventory.IsArchivedItem(id) ? expected : expected with { LastRefreshed = after.LastRefreshed }, after);
        }

        // still exactly 2 seasons, 5 episodes, same ids
        var episodes = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode], AncestorIds = [sw.SeriesId], Recursive = true, DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(true) });
        Assert.Equal(sw.All.Count(i => Library.GetItemById(i) is Episode), episodes.Count);
        Assert.All(episodes, e => Assert.False(e.IsVirtualItem));
        _out.WriteLine($"series scan + 4 endpoints: LTS IFileSystem hits={_f.Log.LtsHits.Count}, probes={_f.Log.Probes}, atime changes={atime.Changes}; endpoints compared={string.Join(",", beforeEndpoints.Keys)}");
    }

    [Fact]
    public async Task Series_SeasonFolderRemovedFromSts_StillSurvivesTheScan()
    {
        var sw = await SetupSeriesAsync("series-2b", "Gone Show");
        foreach (var ep in sw.Season1)
        {
            await Archive.ArchiveFileAsync(new ArchiveFileRequest(ep.Path, sw.Root, [ep.Id], sw.SeriesId, ep.SeasonId), CancellationToken.None);
        }

        // jellyboost-grab (or the user) deletes the now-empty season folder, marker included
        Directory.Delete(Path.GetDirectoryName(sw.Season1[0].Path)!, true);
        var seasonId = sw.Season1[0].SeasonId;
        await ScanAsync();

        Assert.NotNull(Library.GetItemById(seasonId));
        foreach (var ep in sw.Season1)
        {
            Assert.NotNull(Library.GetItemById(ep.Id));
        }
    }

    // ---------------------------------------------------------------- 3. new file into an archived season

    [Fact]
    public async Task Series_NewEpisodeInArchivedSeason_IsPickedUpNormally()
    {
        var sw = await SetupSeriesAsync("series-3", "Growing Show");
        foreach (var ep in sw.Season1)
        {
            await Archive.ArchiveFileAsync(new ArchiveFileRequest(ep.Path, sw.Root, [ep.Id], sw.SeriesId, ep.SeasonId), CancellationToken.None);
        }

        var newFile = Fake(Path.Combine(Path.GetDirectoryName(sw.Season1[0].Path)!, "Growing Show S01E04.mkv"), 2048);
        _f.Log.Reset();
        await ScanAsync();

        var created = Library.FindByPath(newFile, false);
        Assert.NotNull(created);
        var episode = Assert.IsType<Episode>(created);
        Assert.Equal(4, episode.IndexNumber);
        Assert.Equal(sw.Season1[0].SeasonId, episode.SeasonId);
        Assert.Equal(sw.SeriesId, episode.SeriesId);
        Assert.Equal(LocationType.FileSystem, episode.LocationType);
        foreach (var ep in sw.Season1)
        {
            Assert.NotNull(Library.GetItemById(ep.Id)); // the archived ones are still there too
        }

        Assert.True(_f.Log.LtsHits.Count == 0, "LTS hits:\n" + string.Join("\n", _f.Log.LtsHits.Distinct()));
        Assert.Equal(4, Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode], ParentId = sw.Season1[0].SeasonId, DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(true) }).Count);
    }

    // ---------------------------------------------------------------- 4. playback path

    [Fact]
    public async Task Playback_PlaybackInfoAndStaticStream_ServeTheLtsFile_AndResolveThePathPerRequest()
    {
        var lib = await AddLibraryAsync("movies-4", CollectionTypeOptions.movies, "Movie");
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var file = Fake(Path.Combine(lib, "Play Me (2021)", "Play Me (2021).mkv"), 8192);
        await ScanAsync();
        var movie = (Video)Library.FindByPath(file, false)!;
        await SeedStreamsAsync(movie);
        var ltsBytes = await File.ReadAllBytesAsync(file);
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [movie.Id]), CancellationToken.None);
        _f.Log.Reset();

        // PlaybackInfo is answered from the DB: no probe, MediaSource.Path is the LTS path
        using var info = JsonDocument.Parse(await GetAsync(client, $"Items/{movie.Id}/PlaybackInfo?userId={userId}"));
        var source = info.RootElement.GetProperty("MediaSources")[0];
        var sourceId = source.GetProperty("Id").GetString()!;
        Assert.Equal(row.LtsPath, source.GetProperty("Path").GetString());
        Assert.Equal(0, _f.Log.Probes);

        // direct stream serves the LTS bytes, with range support
        using (var full = await client.GetAsync($"Videos/{movie.Id}/stream?static=true&mediaSourceId={sourceId}"))
        {
            Assert.Equal(HttpStatusCode.OK, full.StatusCode);
            Assert.Equal(ltsBytes, await full.Content.ReadAsByteArrayAsync());
        }

        using (var req = new HttpRequestMessage(HttpMethod.Get, $"Videos/{movie.Id}/stream?static=true&mediaSourceId={sourceId}"))
        {
            req.Headers.Range = new RangeHeaderValue(100, 199);
            using var part = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
            Assert.Equal(ltsBytes.AsSpan(100, 100).ToArray(), await part.Content.ReadAsByteArrayAsync());
            Assert.Equal(100, part.Content.Headers.ContentRange?.From);
            Assert.Equal(ltsBytes.Length, part.Content.Headers.ContentRange?.Length);
        }

        // swap to STS (a restore finishing): only the inventory flips; the client, the item and the cached MediaSource still say LTS
        var stsBytes = ltsBytes.Select(b => (byte)(b ^ 0xFF)).ToArray(); // a different copy so the test can tell which file was read
        await File.WriteAllBytesAsync(row.StsPath, stsBytes);
        row.Tier = StorageTier.Sts;
        await Inventory.UpsertAsync(row, CancellationToken.None);
        Assert.Equal(row.LtsPath, Library.GetItemById(movie.Id)!.Path);

        using (var swapped = await client.GetAsync($"Videos/{movie.Id}/stream?static=true&mediaSourceId={sourceId}"))
        {
            Assert.Equal(HttpStatusCode.OK, swapped.StatusCode);
            Assert.Equal(stsBytes, await swapped.Content.ReadAsByteArrayAsync()); // re-resolved from the inventory by MediaSourceId
        }

        // and back to LTS
        row.Tier = StorageTier.Lts;
        await Inventory.UpsertAsync(row, CancellationToken.None);
        using (var back = await client.GetAsync($"Videos/{movie.Id}/stream?static=true&mediaSourceId={sourceId}"))
        {
            Assert.Equal(ltsBytes, await back.Content.ReadAsByteArrayAsync());
        }
    }
}
