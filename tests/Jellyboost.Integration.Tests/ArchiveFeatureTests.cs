using System.Net;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Archive;
using Jellyboost.Archive.Configuration;
using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyboost.Integration.Tests;

/// <summary>The archive core beyond the spike: multi-episode files, alternate versions, specials, replacement files, subtitles, downloads, preparation.</summary>
[Collection("Archive")]
public sealed class ArchiveFeatureTests : ArchiveTestBase, IClassFixture<ArchiveFactory>
{
    public ArchiveFeatureTests(ArchiveFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
    }

    [Fact]
    public void Options_FromConfigAndEnvironment()
    {
        Assert.False(ArchiveOptions.From(new JellyboostArchiveConfiguration(), null).Enabled);
        Assert.False(ArchiveOptions.From(new JellyboostArchiveConfiguration { LtsRoot = "/x" }, null).Enabled); // root without the flag
        Assert.False(ArchiveOptions.From(new JellyboostArchiveConfiguration { Enabled = true }, null).Enabled); // flag without a root
        Assert.Equal("/x", ArchiveOptions.From(new JellyboostArchiveConfiguration { Enabled = true, LtsRoot = "/x" }, null).LtsRoot);
        Assert.Equal("/env", ArchiveOptions.From(new JellyboostArchiveConfiguration(), "/env").LtsRoot); // env enables and overrides
        Assert.Equal("/env", ArchiveOptions.From(new JellyboostArchiveConfiguration { Enabled = true, LtsRoot = "/x" }, "/env").LtsRoot);
        var o = ArchiveOptions.From(new JellyboostArchiveConfiguration { Enabled = true, LtsRoot = "/x", ThrottleWhileStreamingMBps = 5, StsFreeSpaceMarginGB = 2 }, null);
        Assert.Equal(5L * 1024 * 1024, o.ThrottleWhileStreamingBytesPerSecond);
        Assert.Equal(2L * 1024 * 1024 * 1024, o.StsFreeSpaceMarginBytes);
    }

    [Fact]
    public async Task Inventory_IndexedLookups_StatesAndMultiItemRows()
    {
        await ClientAsync();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var season = Guid.NewGuid();
        var series = Guid.NewGuid();
        var file = Guid.NewGuid();
        var sts = Path.Combine(_f.Sts, "inv", "S01E01-E02.mkv");
        var lts = Path.Combine(_f.Lts, "inv", "S01E01-E02.mkv");
        var row = new StorageTier
        {
            FileId = file,
            ItemIds = JsonSerializer.Serialize(new[] { a, b }),
            SeriesId = series,
            SeasonId = season,
            Tier = StorageTier.Lts,
            StsPath = sts,
            LtsPath = lts,
            Sidecars = JsonSerializer.Serialize(new[] { new ArchiveInventory.SidecarPair(Path.ChangeExtension(sts, ".en.srt"), Path.ChangeExtension(lts, ".en.srt")) }),
            Bytes = 10,
            ArrSnapshot = "{\"episodeIds\":[1,2]}",
        };
        await Inventory.UpsertAsync(row, CancellationToken.None);
        try
        {
            // one file, several items: every lookup lands on the same row and the same serving path
            Assert.True(Inventory.IsArchivedItem(a) && Inventory.IsArchivedItem(b));
            Assert.Equal(lts, Inventory.ResolveServingPath(a, "stale"));
            Assert.Equal(lts, Inventory.ResolveServingPath(b, "stale"));
            Assert.Equal(file, Inventory.GetByItem(b)!.FileId);
            Assert.Equal(file, Inventory.GetByPath(sts)!.FileId);
            Assert.Equal(file, Inventory.GetByPath(lts)!.FileId);
            Assert.Equal(file, Assert.Single(Inventory.GetBySeason(season)).FileId);
            Assert.Equal(file, Assert.Single(Inventory.GetBySeries(series)).FileId);
            Assert.True(Inventory.HasArchivedFiles(season) && Inventory.HasArchivedFiles(series));
            Assert.Equal(sts, Inventory.GetLibraryPath(a, lts));
            Assert.Equal("{\"episodeIds\":[1,2]}", Inventory.GetByFile(file)!.ArrSnapshot);

            // sidecars resolve from either side
            Assert.Equal(Path.ChangeExtension(lts, ".en.srt"), Inventory.ResolveFilePath(Path.ChangeExtension(sts, ".en.srt")));
            Assert.Equal(Path.ChangeExtension(lts, ".en.srt"), Inventory.ResolveFilePath(Path.ChangeExtension(lts, ".en.srt")));

            // the states: only LTS, LTS_DRAINING and RESTORING are served from LTS
            foreach (var state in StorageTier.AllStates)
            {
                Assert.True(await Inventory.TryTransitionAsync(file, Inventory.GetByFile(file)!.Tier, state, null, CancellationToken.None));
                var onLts = state is "LTS" or "LTS_DRAINING" or "RESTORING";
                Assert.Equal(onLts, Inventory.IsArchivedItem(a));
                Assert.Equal(onLts, Inventory.HasArchivedFiles(season));
                Assert.Equal(onLts ? lts : sts, Inventory.ResolveServingPath(b, "stale"));
            }

            // compare and swap: the wrong expected state changes nothing
            Assert.False(await Inventory.TryTransitionAsync(file, StorageTier.Lts, StorageTier.Restoring, null, CancellationToken.None));
            Assert.Equal(StorageTier.StsDraining, Inventory.GetByFile(file)!.Tier);

            // a second inventory over the same DB sees what was written
            var reloaded = new ArchiveInventory(_f.Services.GetRequiredService<Jellyboost.Data.JellyboostDatabase>(), Inventory.Options, Microsoft.Extensions.Logging.Abstractions.NullLogger<ArchiveInventory>.Instance);
            await reloaded.LoadAsync(CancellationToken.None);
            Assert.Equal(StorageTier.StsDraining, reloaded.GetByItem(a)!.Tier);
            Assert.Equal("{\"episodeIds\":[1,2]}", reloaded.GetByItem(a)!.ArrSnapshot);
        }
        finally
        {
            await Inventory.RemoveAsync(file, CancellationToken.None);
        }

        Assert.Null(Inventory.GetByItem(a));
        Assert.False(Inventory.HasArchivedFiles(season));
    }

    [Fact]
    public async Task MultiEpisodeFile_StaysOneEpisodeThatSurvivesTheScan()
    {
        var root = await AddLibraryAsync("series-multi", CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var multi = Fake(Path.Combine(root, "Multi Show", "Season 01", "Multi Show S01E01-E02.mkv"), 3000);
        Fake(Path.Combine(root, "Multi Show", "Season 01", "Multi Show S01E03.mkv"), 3001);
        await ScanAsync();

        var ep = Assert.IsType<Episode>(Library.FindByPath(multi, false));
        Assert.Equal(1, ep.IndexNumber);
        Assert.Equal(2, ep.IndexNumberEnd);
        await SeedStreamsAsync(ep);
        await PostAsync(client, $"UserPlayedItems/{ep.Id}?userId={userId}");
        var before = await GetAsync(client, $"Shows/{ep.SeriesId}/Episodes?userId={userId}");

        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(multi, root, [ep.Id], ep.SeriesId, ep.SeasonId), CancellationToken.None);
        _f.Log.Reset();
        await ScanAsync();

        var after = Assert.IsType<Episode>(Library.GetItemById(ep.Id));
        Assert.Equal(2, after.IndexNumberEnd);
        Assert.Equal(row.LtsPath, after.Path);
        Assert.Equal(before, await GetAsync(client, $"Shows/{ep.SeriesId}/Episodes?userId={userId}"));
        Assert.True(_f.Log.LtsHits.Count == 0, string.Join("\n", _f.Log.LtsHits));
        Assert.Empty(_f.Log.ArchiveProbes);
    }

    [Fact]
    public async Task AlternateVersions_BothArchived_KeepTheirIdsAndServeTheirOwnFile()
    {
        var (root, primary, alternate) = await SetupAlternateMovieAsync("movies-alt", "Alt Movie (2020)");
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var altStsPath = Assert.Single(primary.LocalAlternateVersions);
        var primaryBytes = await File.ReadAllBytesAsync(primary.Path);
        var alternateBytes = await File.ReadAllBytesAsync(alternate.Path);

        var rowP = await Archive.ArchiveFileAsync(new ArchiveFileRequest(primary.Path, root, [primary.Id]), CancellationToken.None);
        var rowA = await Archive.ArchiveFileAsync(new ArchiveFileRequest(alternate.Path, root, [alternate.Id]), CancellationToken.None);
        _f.Log.Reset();
        await ScanAsync();

        var p = Assert.IsType<Movie>(Library.GetItemById(primary.Id));
        var a = Assert.IsAssignableFrom<Video>(Library.GetItemById(alternate.Id));
        Assert.Equal(altStsPath, Assert.Single(p.LocalAlternateVersions)); // the alternate keeps its library path, so its id stays derivable
        Assert.Equal(rowP.LtsPath, p.Path);
        Assert.Equal(rowA.LtsPath, a.Path);
        Assert.True(_f.Log.LtsHits.Count == 0, string.Join("\n", _f.Log.LtsHits));

        using var info = JsonDocument.Parse(await GetAsync(client, $"Items/{p.Id}/PlaybackInfo?userId={userId}"));
        var sources = info.RootElement.GetProperty("MediaSources").EnumerateArray().ToDictionary(s => s.GetProperty("Id").GetString()!, s => s.GetProperty("Path").GetString()!);
        Assert.Equal(2, sources.Count);
        Assert.Equal(rowP.LtsPath, sources[p.Id.ToString("N")]);
        Assert.Equal(rowA.LtsPath, sources[a.Id.ToString("N")]);

        using var s1 = await client.GetAsync($"Videos/{p.Id}/stream?static=true&mediaSourceId={p.Id:N}");
        using var s2 = await client.GetAsync($"Videos/{p.Id}/stream?static=true&mediaSourceId={a.Id:N}");
        Assert.Equal(primaryBytes, await s1.Content.ReadAsByteArrayAsync());
        Assert.Equal(alternateBytes, await s2.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task AlternateVersions_OnlyTheAlternateArchived_IsStillAVersionOfThePrimary()
    {
        var (root, primary, alternate) = await SetupAlternateMovieAsync("movies-alt2", "Part Movie (2021)");
        var altStsPath = Assert.Single(primary.LocalAlternateVersions);
        await Archive.ArchiveFileAsync(new ArchiveFileRequest(alternate.Path, root, [alternate.Id]), CancellationToken.None);

        _f.Log.Reset();
        await ScanAsync();

        var p = Assert.IsType<Movie>(Library.GetItemById(primary.Id));
        Assert.Equal(altStsPath, Assert.Single(p.LocalAlternateVersions)); // the scan found only one file on STS, the hook keeps the archived one
        Assert.NotNull(Library.GetItemById(alternate.Id));
        Assert.True(_f.Log.LtsHits.Count == 0, string.Join("\n", _f.Log.LtsHits));
    }

    [Fact]
    public async Task Specials_Season00_FollowsTheSameRules()
    {
        var root = await AddLibraryAsync("series-spec", CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var special = Fake(Path.Combine(root, "Spec Show", "Season 00", "Spec Show S00E01.mkv"), 1500);
        var regular = Fake(Path.Combine(root, "Spec Show", "Season 01", "Spec Show S01E01.mkv"), 1501);
        await ScanAsync();

        var sp = Assert.IsType<Episode>(Library.FindByPath(special, false));
        var rg = Assert.IsType<Episode>(Library.FindByPath(regular, false));
        var seasonZero = Assert.IsType<Season>(Library.GetItemById(sp.SeasonId));
        Assert.Equal(0, seasonZero.IndexNumber);
        await SeedStreamsAsync(sp);
        await SeedStreamsAsync(rg);
        await PostAsync(client, $"UserPlayedItems/{sp.Id}?userId={userId}");
        var seriesId = sp.SeriesId;
        var before = await EndpointsAsync(client, userId, seriesId);
        var specialsBefore = await GetAsync(client, $"Shows/{seriesId}/Episodes?userId={userId}&season=0");

        await Archive.ArchiveFileAsync(new ArchiveFileRequest(special, root, [sp.Id], seriesId, sp.SeasonId), CancellationToken.None);
        _f.Log.Reset();
        await ScanAsync();
        var after = await EndpointsAsync(client, userId, seriesId);

        Assert.NotNull(Library.GetItemById(seasonZero.Id));
        Assert.NotNull(Library.GetItemById(sp.Id));
        Assert.Equal(LocationType.FileSystem, Library.GetItemById(sp.Id)!.LocationType);
        foreach (var (name, json) in before)
        {
            Assert.Equal(json, after[name]);
        }

        Assert.Equal(specialsBefore, await GetAsync(client, $"Shows/{seriesId}/Episodes?userId={userId}&season=0"));
        Assert.True(_f.Log.LtsHits.Count == 0, string.Join("\n", _f.Log.LtsHits));
    }

    [Fact]
    public async Task ReplacementFile_BecomesTheStsCopy_AndTheLtsCopyIsQueuedForDeletion()
    {
        var lib = await AddLibraryAsync("movies-repl", CollectionTypeOptions.movies, "Movie");
        var client = await ClientAsync();
        var mover = _f.Services.GetRequiredService<ArchiveMover>();
        mover.DeferredDeletesPaused = true; // the archive just wrote LTS (and earlier tests read it), so the disk counts as awake: this test observes the queue
        var userId = await UserIdAsync(client);
        var file = Fake(Path.Combine(lib, "Replace Me (2018)", "Replace Me (2018).mkv"), 4000);
        await ScanAsync();
        var movie = (Video)Library.FindByPath(file, false)!;
        await SeedStreamsAsync(movie);
        await PostAsync(client, $"UserPlayedItems/{movie.Id}?userId={userId}");
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [movie.Id]), CancellationToken.None);
        Assert.True(Inventory.IsArchivedItem(movie.Id));

        // an upgrade lands at the same STS name
        var replacement = new byte[5000];
        new Random(7).NextBytes(replacement);
        await File.WriteAllBytesAsync(file, replacement);
        await ScanAsync();

        var item = Library.GetItemById(movie.Id)!;
        Assert.Equal(file, item.Path); // same ItemId, back on STS
        var now = Inventory.GetByItem(movie.Id)!;
        Assert.Equal(StorageTier.Sts, now.Tier);
        Assert.Equal(replacement.Length, now.Bytes);
        Assert.False(Inventory.IsArchivedItem(movie.Id));
        Assert.Equal(file, Inventory.ResolveServingPath(movie.Id, row.LtsPath));
        var deletes = await Inventory.GetPendingLtsDeletesAsync(CancellationToken.None);
        var request = Assert.Single(deletes, d => d.LtsPath == row.LtsPath);
        Assert.Equal("replaced", request.Reason);
        Assert.Equal(row.FileId, request.FileId);
        await Task.Delay(400); // the mover's maintenance loop has had its chances: the delete is only recorded until the disk is awake and it runs
        Assert.True(File.Exists(row.LtsPath));
        Assert.Single(await Inventory.GetPendingLtsDeletesAsync(CancellationToken.None), d => d.LtsPath == row.LtsPath);
        Assert.True((await GetAsync(client, $"Users/{userId}/Items/{movie.Id}")).Contains("\"Played\":true", StringComparison.Ordinal));

        using var stream = await client.GetAsync($"Videos/{movie.Id}/stream?static=true&mediaSourceId={movie.Id:N}");
        Assert.Equal(replacement, await stream.Content.ReadAsByteArrayAsync());

        // the disk wakes up (somebody plays an archived file): the queued delete runs
        mover.DeferredDeletesPaused = false;
        _f.Services.GetRequiredService<FileReaderRegistry>().NoteLtsActivity();
        await _f.Services.GetRequiredService<ArchiveWorker>().MaintenanceAsync(CancellationToken.None);
        Assert.False(File.Exists(row.LtsPath));
        Assert.DoesNotContain(await Inventory.GetPendingLtsDeletesAsync(CancellationToken.None), d => d.LtsPath == row.LtsPath);
    }

    [Fact]
    public async Task SubtitlesAndDownloads_AreServedFromTheCurrentTier()
    {
        var lib = await AddLibraryAsync("movies-sub", CollectionTypeOptions.movies, "Movie");
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var file = Fake(Path.Combine(lib, "Sub Movie (2022)", "Sub Movie (2022).mkv"), 6000);
        var srt = Path.Combine(lib, "Sub Movie (2022)", "Sub Movie (2022).en.srt");
        await File.WriteAllTextAsync(srt, "1\n00:00:01,000 --> 00:00:02,000\nHello from LTS\n\n");
        await ScanAsync();
        var movie = (Video)Library.FindByPath(file, false)!;
        await SeedStreamsAsync(movie, new MediaStream { Index = 2, Type = MediaStreamType.Subtitle, Codec = "srt", IsExternal = true, Path = srt, Language = "eng" });
        var ltsBytes = await File.ReadAllBytesAsync(file);

        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [movie.Id]), CancellationToken.None);
        var ltsSrt = Path.ChangeExtension(row.LtsPath, ".en.srt");
        Assert.True(File.Exists(ltsSrt));
        var sub = Assert.Single(_f.Services.GetRequiredService<IMediaSourceManager>().GetMediaStreams(movie.Id), s => s.Type == MediaStreamType.Subtitle);
        Assert.Equal(ltsSrt, sub.Path); // rewritten when the file moved

        var url = $"Videos/{movie.Id}/{movie.Id:N}/Subtitles/2/Stream.srt";
        Assert.Contains("Hello from LTS", await GetAsync(client, url), StringComparison.Ordinal);
        using (var download = await client.GetAsync($"Items/{movie.Id}/Download"))
        {
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(ltsBytes, await download.Content.ReadAsByteArrayAsync());
        }

        using (var raw = await client.GetAsync($"Items/{movie.Id}/File"))
        {
            Assert.Equal(ltsBytes, await raw.Content.ReadAsByteArrayAsync());
        }

        // a restore finishes: only the inventory flips (the DB still says LTS); the copy on STS differs so we can tell
        var stsBytes = ltsBytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
        await File.WriteAllBytesAsync(row.StsPath, stsBytes);
        await File.WriteAllTextAsync(srt, "1\n00:00:01,000 --> 00:00:02,000\nHello from STS\n\n");
        Assert.True(await Inventory.TryTransitionAsync(row.FileId, StorageTier.Lts, StorageTier.StsDraining, null, CancellationToken.None));

        Assert.Contains("Hello from STS", await GetAsync(client, url), StringComparison.Ordinal);
        using (var download = await client.GetAsync($"Items/{movie.Id}/Download"))
        {
            Assert.Equal(stsBytes, await download.Content.ReadAsByteArrayAsync());
        }

        using (var raw = await client.GetAsync($"Items/{movie.Id}/File"))
        {
            Assert.Equal(stsBytes, await raw.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public async Task Preparation_CopiesImagesNextToMediaIntoTheInternalPath_AndAFullRefreshNeverTouchesLts()
    {
        var lib = await AddLibraryAsync("movies-prep", CollectionTypeOptions.movies, "Movie");
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var dir = Path.Combine(lib, "Prep Movie (2023)");
        var file = Fake(Path.Combine(dir, "Prep Movie (2023).mkv"), 2500);
        var poster = Path.Combine(dir, "Prep Movie (2023)-poster.png");
        await File.WriteAllBytesAsync(poster, Convert.FromBase64String(Png));
        await File.WriteAllTextAsync(Path.Combine(dir, "Prep Movie (2023).nfo"), "<movie><title>Prep</title></movie>");
        await ScanAsync();
        var movie = (Video)Library.FindByPath(file, false)!;
        await SeedStreamsAsync(movie);
        movie.SetImagePath(ImageType.Primary, 0, new FileSystemMetadata { FullName = poster, Exists = true, LastWriteTimeUtc = File.GetLastWriteTimeUtc(poster), Length = new FileInfo(poster).Length });
        await movie.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, CancellationToken.None);
        Assert.Equal(poster, movie.GetImagePath(ImageType.Primary, 0));

        var result = await _f.Services.GetRequiredService<ArchivePreparationService>().PrepareAsync(movie.Id, CancellationToken.None);
        Assert.Equal(1, result.ImagesCopied);
        Assert.True(result.NfoCopied);
        var copy = Library.GetItemById(movie.Id)!.GetImagePath(ImageType.Primary, 0);
        Assert.StartsWith(movie.GetInternalMetadataPath(), copy, StringComparison.Ordinal);
        Assert.True(File.Exists(copy));

        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [movie.Id]), CancellationToken.None);
        Assert.False(File.Exists(poster)); // the sidecar moved with the file...
        Assert.True(File.Exists(Path.Combine(row.LtsPath, "..", "Prep Movie (2023)-poster.png")));
        Assert.True(File.Exists(copy)); // ...but the image the item uses stayed on STS
        var before = await SnapshotAsync(client, userId, movie.Id);

        // explicit full refresh of the archived item: remote providers only (none enabled here), nothing read or written on LTS
        using var atime = new AtimeWatch(row.LtsPath, _f.Lts);
        _f.Log.Reset();
        var options = new MetadataRefreshOptions(new DirectoryService(_f.Services.GetRequiredService<IFileSystem>()))
        {
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = MetadataRefreshMode.FullRefresh,
        };
        await Library.GetItemById(movie.Id)!.RefreshMetadata(options, CancellationToken.None);

        Assert.True(_f.Log.LtsHits.Count == 0, string.Join("\n", _f.Log.LtsHits.Distinct()));
        Assert.Empty(_f.Log.ArchiveProbes);
        atime.AssertUntouched();
        Assert.False(File.Exists(Path.ChangeExtension(row.LtsPath, ".nfo.new")));
        var after = await SnapshotAsync(client, userId, movie.Id);
        Assert.Equal(before.Images, after.Images);
        Assert.Equal(row.LtsPath, after.Path);
        Assert.Equal(before.Streams, after.Streams);
    }

    private async Task<(string Root, Movie Primary, Video Alternate)> SetupAlternateMovieAsync(string library, string folder)
    {
        var root = await AddLibraryAsync(library, CollectionTypeOptions.movies, "Movie");
        var first = Fake(Path.Combine(root, folder, folder + " - 1080p.mkv"), 7001);
        Fake(Path.Combine(root, folder, folder + " - 720p.mkv"), 7002);
        await ScanAsync();

        var primary = Assert.IsType<Movie>(Library.FindByPath(first, false));
        var alternateId = Assert.Single(Library.GetLocalAlternateVersionIds(primary));
        var alternate = Assert.IsAssignableFrom<Video>(Library.GetItemById(alternateId));
        await SeedStreamsAsync(primary);
        await SeedStreamsAsync(alternate);
        return (root, primary, alternate);
    }
}
