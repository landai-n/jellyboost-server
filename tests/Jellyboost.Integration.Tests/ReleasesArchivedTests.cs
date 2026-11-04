using System.Net;
using System.Text.Json;
using Jellyboost.Archive;
using Jellyboost.Archive.Arr;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Jellyboost.Releases;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>"Better version" on titles whose files are on the archive disk: the same answers and the same search as for any other title.</summary>
public sealed partial class ReleasesEndpointTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static string? Phase(JsonElement view)
        => view.TryGetProperty("preparing", out var p) && p.ValueKind == JsonValueKind.Object ? p.GetProperty("phase").GetString() : null;

    private async Task<JsonElement> GetJsonAsync(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync($"/Jellyboost/Releases/{id}");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private Task UntilAsync(Func<bool> condition, string what) => UntilAsync(() => Task.FromResult(condition()), what);

    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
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

    private static MediaStream Audio(int index, string language) => new() { Index = index, Type = MediaStreamType.Audio, Codec = "ac3", Channels = 6, Language = language };

    private static MediaStream Subs(int index, string language) => new() { Index = index, Type = MediaStreamType.Subtitle, Codec = "subrip", Language = language };

    private async Task TagAsync(Guid id, MetadataProvider provider, string value)
    {
        var item = Library.GetItemById(id)!;
        item.SetProviderId(provider, value);
        await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
    }

    private async Task<(string Lib, string File, Guid Id)> TaggedMovieAsync(string name, string tmdb, params MediaStream[] extra)
    {
        var (lib, file, id) = await MovieAsync(name);
        await SeedStreamsAsync((Video)Library.GetItemById(id)!, extra);
        await TagAsync(id, MetadataProvider.Tmdb, tmdb);
        return (lib, file, id);
    }

    private async Task<(string Library, Guid[] Episodes, string[] Files, Guid SeriesId)> SeriesAsync(string name, string tvdb)
    {
        var root = await AddLibraryAsync("series-" + name, CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
        var files = Enumerable.Range(1, 3).Select(e => Fake(Path.Combine(root, name, "Season 01", $"{name} S01E0{e}.mkv"), 1024 + e)).ToArray();
        await ScanAsync();
        var episodes = files.Select(f => Assert.IsType<Episode>(Library.FindByPath(f, false))).ToArray();
        foreach (var e in episodes)
        {
            await SeedStreamsAsync(e, Subs(2, "eng"));
        }

        await TagAsync(episodes[0].SeriesId, MetadataProvider.Tvdb, tvdb);
        return (root, episodes.Select(e => e.Id).ToArray(), files, episodes[0].SeriesId);
    }

    private void ArrKnows(string language, string app = "radarr")
    {
        _f.Arr.Reset();
        _f.Arr.Titles = q => new ArrTitleInfo(q.Service, 11, "Title", language);
    }

    [Fact]
    public async Task Tier_OfAnArchivedMovie_WithNoLiveTier_IsMeasuredFromTheDatabase_AndNeverTouchesLts()
    {
        var (lib, file, id) = await TaggedMovieAsync("Measured", "9001", Audio(2, "fre"), Subs(3, "eng"));
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [id]), CancellationToken.None);
        Assert.True(Inventory.IsArchivedItem(id));
        ArrKnows("English");
        _r.Releases.Lookup = """{"items":[]}""";
        _r.Releases.Reset();
        _f.Log.Reset();
        using var atime = new AtimeWatch(row.LtsPath, _f.Lts);
        var client = await CamelClientAsync();

        var first = await GetJsonAsync(client, id);
        var second = await GetJsonAsync(client, id);

        Assert.Equal("measured", first.GetProperty("source").GetString());
        Assert.Equal("standard", first.GetProperty("ladder").GetString());
        Assert.Equal(1, first.GetProperty("archivedCount").GetInt32());
        Assert.Equal(2, first.GetProperty("summary").GetProperty("worstTier").GetInt32()); // both audios, English subs only
        Assert.Equal([1], first.GetProperty("betterTiers").EnumerateArray().Select(e => e.GetInt32()).ToArray());
        var tier = Assert.Single(first.GetProperty("items").EnumerateArray());
        Assert.True(tier.GetProperty("measured").GetBoolean());
        Assert.Equal(2, tier.GetProperty("effectiveTier").GetInt32());
        Assert.Equal("measured", second.GetProperty("source").GetString());
        Assert.Single(_f.Arr.Calls, c => c == "find-title"); // the original language is asked of the arr once
        var db = _f.Services.GetRequiredService<JellyboostDatabase>().CreateContext();
        Assert.Equal("English", Assert.Single(db.ReleasesTitleLanguages, l => l.Key == "radarr:tmdb:9001").Language);
        Assert.All(_r.Releases.Requests, r => Assert.DoesNotContain(_f.Lts, r.Body, StringComparison.Ordinal));
        Assert.Empty(_f.Log.LtsHits);
        atime.AssertUntouched();
    }

    [Fact]
    public async Task Tier_UsesTheFrenchLadder_WhenTheArrSaysFrench_AndTheStandardOneWhenItDoesNotKnow()
    {
        var (lib, file, id) = await TaggedMovieAsync("Lang", "9002", Audio(2, "fra"), Subs(3, "eng"));
        var other = await TaggedMovieAsync("Unknown", "9003", Audio(2, "fra"), Subs(3, "eng"));
        await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [id]), CancellationToken.None);
        _r.Releases.Lookup = """{"items":[]}""";
        var client = await CamelClientAsync();

        _f.Arr.Reset();
        _f.Arr.Titles = q => q.TmdbId == 9002 ? new ArrTitleInfo(q.Service, 1, "L", "French") : null;
        var french = await GetJsonAsync(client, id);
        var unknown = await GetJsonAsync(client, other.Id);

        Assert.Equal("french", french.GetProperty("ladder").GetString());
        Assert.Equal(2, french.GetProperty("summary").GetProperty("worstTier").GetInt32()); // French audio, English subs
        Assert.Equal("standard", unknown.GetProperty("ladder").GetString());
        Assert.Equal(2, unknown.GetProperty("summary").GetProperty("worstTier").GetInt32()); // unknown original: any audio counts, plus a French audio
        Assert.Equal("measured", unknown.GetProperty("source").GetString());
    }

    [Fact]
    public async Task Tier_WhenTheArrIsDown_UsesTheStandardLadder_AndRetriesTheLanguageLater()
    {
        var (_, _, id) = await TaggedMovieAsync("ArrDown", "9004", Subs(2, "eng"));
        _f.Arr.Reset();
        _f.Arr.Down = true;
        _r.Releases.Lookup = """{"items":[]}""";
        var client = await CamelClientAsync();

        var view = await GetJsonAsync(client, id);

        Assert.Equal("measured", view.GetProperty("source").GetString());
        Assert.Equal(4, view.GetProperty("summary").GetProperty("worstTier").GetInt32());
        _f.Arr.Reset();
    }

    [Fact]
    public async Task Tier_OfAnArchivedSeries_IsMeasuredPerEpisode()
    {
        var (root, episodes, files, seriesId) = await SeriesAsync("Bref", "7001");
        for (var i = 0; i < 3; i++)
        {
            await Archive.ArchiveFileAsync(new ArchiveFileRequest(files[i], root, [episodes[i]], seriesId, ((Episode)Library.GetItemById(episodes[i])!).SeasonId), CancellationToken.None);
        }

        ArrKnows("English");
        _r.Releases.Lookup = """{"items":[]}""";
        _r.Releases.Reset();
        _f.Log.Reset();
        var client = await CamelClientAsync();

        var view = await GetJsonAsync(client, seriesId);

        Assert.Equal("measured", view.GetProperty("source").GetString());
        Assert.Equal(3, view.GetProperty("fileCount").GetInt32());
        Assert.Equal(3, view.GetProperty("archivedCount").GetInt32());
        Assert.Equal(3, view.GetProperty("summary").GetProperty("known").GetInt32());
        Assert.Equal(4, view.GetProperty("summary").GetProperty("worstTier").GetInt32());
        Assert.Equal(3, view.GetProperty("items").GetArrayLength());
        Assert.All(view.GetProperty("items").EnumerateArray(), i => Assert.Equal("sonarr", i.GetProperty("app").GetString()));
        Assert.Contains("S01E01", view.GetProperty("items")[0].GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Single(_f.Arr.Calls, c => c == "find-title"); // one call for the whole series
        Assert.Empty(_f.Log.LtsHits);
    }

    [Fact]
    public async Task Tier_OfAFileOnTheLibraryDisk_ThatArrReleasesDoesNotTrack_IsMeasuredToo()
    {
        var (_, _, id) = await TaggedMovieAsync("Untracked", "9005", Subs(2, "eng"));
        ArrKnows("English");
        _r.Releases.Lookup = """{"items":[]}""";
        var client = await CamelClientAsync();

        var view = await GetJsonAsync(client, id);

        Assert.Equal("measured", view.GetProperty("source").GetString());
        Assert.Equal(0, view.GetProperty("archivedCount").GetInt32());
        Assert.Equal(4, view.GetProperty("summary").GetProperty("worstTier").GetInt32());
    }

    [Fact]
    public async Task Search_OfAnArchivedMovie_WaitsForTheArr_ThenWalksOnStsPathsOnly()
    {
        var (lib, file, id) = await TaggedMovieAsync("Waits", "9006", Subs(2, "eng"));
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [id]), CancellationToken.None);
        ArrKnows("English");
        _r.Releases.Lookup = """{"items":[]}"""; // the arr dropped the missing file
        _r.Releases.Reset();
        var client = await CamelClientAsync();

        using var response = await client.PostAsync($"/Jellyboost/Releases/{id}/Search", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // restored, but arr-releases does not know the file yet: the panel waits, the arr is asked to rescan, arr-releases to reread
        await UntilAsync(async () => Phase(await GetJsonAsync(client, id)) == "waiting-for-arr", "the wait for the arr");
        Assert.False(Inventory.IsArchivedItem(id));
        var waiting = (await GetJsonAsync(client, id)).GetProperty("preparing");
        Assert.Equal((1, 1), (waiting.GetProperty("files").GetInt32(), waiting.GetProperty("filesReady").GetInt32()));
        await UntilAsync(() => _f.Arr.Calls.Contains("rescan") && _r.Releases.Requests.Any(r => r.Route == "POST /rescan"), "the rescans");
        Assert.DoesNotContain(_r.Releases.Requests, r => r.Route == "POST /walks");

        // now it knows the file
        _r.Releases.Lookup = Lookup(4);
        await UntilAsync(() => _r.Releases.Requests.Any(r => r.Route == "POST /walks"), "the walk to start");
        var walk = Assert.Single(_r.Releases.Requests, r => r.Route == "POST /walks");
        Assert.Contains(Path.GetFileName(file), walk.Body, StringComparison.Ordinal);
        Assert.All(_r.Releases.Requests, r => Assert.DoesNotContain(row.LtsPath, r.Body, StringComparison.Ordinal));
        Assert.All(_r.Releases.Requests, r => Assert.DoesNotContain(_f.Lts, r.Body, StringComparison.Ordinal));
        await UntilAsync(async () => Phase(await GetJsonAsync(client, id)) is null, "the pending search to be gone");

        // the policy's idle rule counts the restore as a use: the file is not queued to go back at once
        var jobs = await _f.Services.GetRequiredService<ArchiveJobStore>().ListAsync(null, 0, 50);
        Assert.Contains(jobs.Jobs, j => j.Kind == ArchiveJob.KindRestore && j.Origin == ArchiveJob.OriginManual && j.ItemId.Equals(id));
        Assert.DoesNotContain(jobs.Jobs, j => j.Kind == ArchiveJob.KindArchive && j.ItemId.Equals(id) && ArchiveJob.IsActive(j.State) && j.CreatedAt > row.MovedAt);
        Assert.NotNull(Inventory.GetByItem(id)!.MovedAt);
    }

    [Fact]
    public async Task Search_OfAPartlyArchivedSeason_RestoresOnlyTheArchivedFiles_ThenWalksAllOfThem()
    {
        var (root, episodes, files, seriesId) = await SeriesAsync("Partly", "7002");
        var seasonId = ((Episode)Library.GetItemById(episodes[0])!).SeasonId;
        for (var i = 0; i < 2; i++)
        {
            await Archive.ArchiveFileAsync(new ArchiveFileRequest(files[i], root, [episodes[i]], seriesId, seasonId), CancellationToken.None);
        }

        ArrKnows("English");
        _r.Releases.LookupFor = _ => """{"items":[""" + string.Join(",", Enumerable.Range(1, 3).Select(n => $$"""{"app":"sonarr","id":{{n}},"title":"E{{n}}","seriesTitle":"Partly","season":1,"episode":{{n}},"originalLanguage":"English","tier":4,"effectiveTier":4,"dub":{"status":"yes"},"walk":null}""")) + "]}";
        _r.Releases.Reset();
        var client = await CamelClientAsync();
        var store = _f.Services.GetRequiredService<ArchiveJobStore>();
        var before = (await store.ListAsync(null, 0, 500)).Jobs.Count(j => j.Kind == ArchiveJob.KindRestore);

        using var response = await client.PostAsync($"/Jellyboost/Releases/{seasonId}/Search", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await UntilAsync(() => _r.Releases.Requests.Any(r => r.Route == "POST /walks"), "the walk to start");

        var restores = (await store.ListAsync(null, 0, 500)).Jobs.Where(j => j.Kind == ArchiveJob.KindRestore).ToList();
        Assert.Equal(before + 2, restores.Count);
        Assert.Equal(new HashSet<Guid>([episodes[0], episodes[1]]), restores.Skip(0).Select(j => j.ItemId).Where(i => episodes.Contains(i)).ToHashSet());
        var walk = Assert.Single(_r.Releases.Requests, r => r.Route == "POST /walks");
        Assert.All(files, f => Assert.Contains(Path.GetFileName(f), walk.Body, StringComparison.Ordinal));
        Assert.DoesNotContain(_f.Lts, walk.Body, StringComparison.Ordinal);
        Assert.All(episodes, e => Assert.False(Inventory.IsArchivedItem(e)));
    }

    [Fact]
    public async Task Search_OfAFileOnTheLibraryDisk_NeverRestoresAnything()
    {
        var (_, _, id) = await MovieAsync("Plain");
        _r.Releases.Lookup = Lookup(4);
        _r.Releases.Reset();
        var client = await CamelClientAsync();
        var store = _f.Services.GetRequiredService<ArchiveJobStore>();
        var before = (await store.ListAsync(null, 0, 500)).Total;

        using var response = await client.PostAsync($"/Jellyboost/Releases/{id}/Search", null);

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Phase(json.GetProperty("item")));
        Assert.Single(_r.Releases.Requests, r => r.Route == "POST /walks");
        Assert.Equal(before, (await store.ListAsync(null, 0, 500)).Total);
    }

    [Fact]
    public async Task Cancel_DuringPreparation_DropsThePendingSearch_AndTheQueuedRestore()
    {
        var (lib, file, id) = await TaggedMovieAsync("Cancelled", "9007", Subs(2, "eng"));
        await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [id]), CancellationToken.None);
        ArrKnows("English");
        _r.Releases.Lookup = Lookup(4);
        _r.Releases.Reset();
        var client = await CamelClientAsync();
        var store = _f.Services.GetRequiredService<ArchiveJobStore>();
        _f.Disk.Prefix = _f.Sts;
        _f.Disk.FreeBytes = 0; // the restore stays queued: no room on the library disk
        try
        {
            using var response = await client.PostAsync($"/Jellyboost/Releases/{id}/Search", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var view = await GetJsonAsync(client, id);
            Assert.Equal("restoring", Phase(view));
            var job = Assert.Single((await store.ListAsync(null, 0, 500)).Jobs, j => j.Kind == ArchiveJob.KindRestore && j.ItemId.Equals(id) && ArchiveJob.IsActive(j.State));

            using var cancel = await client.DeleteAsync($"/Jellyboost/Releases/{id}/Search");

            var cancelled = JsonDocument.Parse(await cancel.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
            Assert.Equal(1, cancelled.GetProperty("cancelled").GetInt32());
            Assert.Equal(ArchiveJob.Cancelled, (await store.GetAsync(job.Id))!.State);
            Assert.Null(Phase(await GetJsonAsync(client, id)));
            Assert.True(Inventory.IsArchivedItem(id)); // still on the archive disk, as it was
        }
        finally
        {
            _f.Disk.FreeBytes = null;
        }

        await Task.Delay(600);
        Assert.DoesNotContain(_r.Releases.Requests, r => r.Route == "POST /walks");
        Assert.True(Inventory.IsArchivedItem(id));
    }

    [Fact]
    public async Task Cancel_AfterTheRestoreRan_LeavesTheRestoredFileAlone()
    {
        var (lib, file, id) = await TaggedMovieAsync("CancelLate", "9008", Subs(2, "eng"));
        await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [id]), CancellationToken.None);
        ArrKnows("English");
        _r.Releases.Lookup = """{"items":[]}"""; // arr-releases never learns the file: the search stays pending
        _r.Releases.Reset();
        var client = await CamelClientAsync();

        using var response = await client.PostAsync($"/Jellyboost/Releases/{id}/Search", null);
        await UntilAsync(async () => Phase(await GetJsonAsync(client, id)) == "waiting-for-arr", "the wait for the arr");

        using var cancel = await client.DeleteAsync($"/Jellyboost/Releases/{id}/Search");

        Assert.Equal(1, JsonDocument.Parse(await cancel.Content.ReadAsStringAsync()).RootElement.GetProperty("cancelled").GetInt32());
        Assert.False(Inventory.IsArchivedItem(id));
        Assert.True(File.Exists(file));
        Assert.Null(Phase(await GetJsonAsync(client, id)));
    }

    [Fact]
    public async Task ArrReleasesNeverLearningTheFile_DropsThePendingSearchAfterTheTimeout()
    {
        var (lib, file, id) = await TaggedMovieAsync("TimesOut", "9009", Subs(2, "eng"));
        await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [id]), CancellationToken.None);
        ArrKnows("English");
        _r.Releases.Lookup = """{"items":[]}""";
        _r.Releases.Reset();
        var client = await CamelClientAsync();
        var before = _r.Preparation.ArrTimeout;
        _r.Preparation.ArrTimeout = TimeSpan.FromMilliseconds(500);
        try
        {
            using var response = await client.PostAsync($"/Jellyboost/Releases/{id}/Search", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            await UntilAsync(async () => Phase(await GetJsonAsync(client, id)) is null, "the search to be dropped");
        }
        finally
        {
            _r.Preparation.ArrTimeout = before;
        }

        Assert.DoesNotContain(_r.Releases.Requests, r => r.Route == "POST /walks");
        Assert.False(Inventory.IsArchivedItem(id)); // the file stays restored
    }

    [Fact]
    public async Task PendingSearch_SurvivesARestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "jb-releases-restart-" + Guid.NewGuid().ToString("N")[..8]);
        Guid id;
        string file;
        string? savedToken;
        using (var first = new ReleasesFactory(new ArchiveFactoryOptions(Enabled: true, Root: root)))
        {
            var h = new RestartHarness(first, _out);
            (id, file) = await h.PrepareAsync();
            var client = await h.CamelAsync();
            first.Disk.Prefix = first.Sts;
            first.Disk.FreeBytes = 0; // still waiting for room when the server stops
            using var response = await client.PostAsync($"/Jellyboost/Releases/{id}/Search", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("restoring", Phase(await ReadAsync(client, id)));
            Assert.Equal(1, first.Services.GetRequiredService<JellyboostDatabase>().CreateContext().ReleasesPendingSearches.Count());
            savedToken = first.Token;
        }

        using var second = new ReleasesFactory(new ArchiveFactoryOptions(Enabled: true, Root: root));
        second.Token = savedToken; // the sign-in is in the data directory too
        second.Arr.Titles = q => new ArrTitleInfo(q.Service, 1, "T", "English");
        second.Releases.Lookup = """{"items":[]}""";
        var h2 = new RestartHarness(second, _out);
        var client2 = await h2.CamelAsync();

        // the pending search is back, with the restore it queued (still waiting out its deferral: make it due, as ten minutes later it would be)
        Assert.NotNull(second.Services.GetRequiredService<IReleasesPreparation>().Get(id));
        var store = second.Services.GetRequiredService<ArchiveJobStore>();
        var job = Assert.Single((await store.ListAsync(null, 0, 50)).Jobs, j => j.Kind == ArchiveJob.KindRestore && ArchiveJob.IsActive(j.State));
        await store.UpdateAsync(job.Id, j =>
        {
            j.NextAttemptAt = null;
            j.DeferReason = null;
        });
        await UntilAsync(async () => Phase(await ReadAsync(client2, id)) == "waiting-for-arr", "the restore to finish after the restart");
        Assert.True(File.Exists(file));
        second.Releases.Lookup = Lookup(4);
        await UntilAsync(() => second.Releases.Requests.Any(r => r.Route == "POST /walks"), "the walk to start after the restart");
        Assert.All(second.Releases.Requests, r => Assert.DoesNotContain(second.Lts, r.Body, StringComparison.Ordinal));
        Assert.Equal(0, second.Services.GetRequiredService<JellyboostDatabase>().CreateContext().ReleasesPendingSearches.Count());
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync($"/Jellyboost/Releases/{id}");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private sealed class RestartHarness : ArchiveTestBase
    {
        private readonly ReleasesFactory _factory;

        public RestartHarness(ReleasesFactory factory, ITestOutputHelper output)
            : base(factory, output)
        {
            _factory = factory;
        }

        public async Task<HttpClient> CamelAsync()
        {
            var client = await ClientAsync();
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json; profile=\"CamelCase\"");
            return client;
        }

        public async Task<(Guid Id, string File)> PrepareAsync()
        {
            var lib = await AddLibraryAsync("movies-restart", CollectionTypeOptions.movies, "Movie");
            var file = Fake(Path.Combine(lib, "Restart (2020)", "Restart (2020).mkv"), 2048);
            await ScanAsync();
            var movie = (Video)Library.FindByPath(file, false)!;
            await SeedStreamsAsync(movie, Subs(2, "eng"));
            movie.SetProviderId(MetadataProvider.Tmdb, "9100");
            await movie.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
            await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [movie.Id]), CancellationToken.None);
            _factory.Arr.Titles = q => new ArrTitleInfo(q.Service, 1, "T", "English");
            _factory.Releases.Lookup = """{"items":[]}""";
            return (movie.Id, file);
        }
    }
}
