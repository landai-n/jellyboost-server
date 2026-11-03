using System.Text.Json.Nodes;
using Xunit;

namespace Jellyboost.Archive.Arr.Tests;

public class ArrArchiveClientTests
{
    private const string Ep1 = "/media/series/Show (2020)/Season 01/Show - S01E01.mkv";
    private const string Ep23 = "/media/series/Show (2020)/Season 01/Show - S01E02-E03.mkv";
    private const string Ep4 = "/media/series/Show (2020)/Season 01/Show - S01E04.mkv";
    private const string Movie = "/media/movies/Heat (1995)/Heat (1995) Bluray-1080p.mkv";

    [Fact]
    public async Task SnapshotMovie_RecordsIdsQualityAndTier()
    {
        var f = new Fixture(FakeArr.Seeded());
        var s = await f.Client.SnapshotAsync(ArrTarget.Movie(Movie));

        Assert.True(s.Captured);
        Assert.Equal(3, s.Movie!.MovieId);
        Assert.Equal(949, s.Movie.TmdbId);
        Assert.True(s.Movie.Monitored);
        Assert.Equal(30, s.Movie.File!.FileId);
        Assert.Equal("Bluray-1080p", s.Movie.File.Quality);
        Assert.Equal(new[] { "x265" }, s.Movie.File.CustomFormats);
        Assert.Equal(50, s.Movie.File.CustomFormatScore);
        var tier = Assert.Single(s.Tiers);
        Assert.Equal("1080p", tier.EffectiveLabel);
        Assert.Equal(Movie, tier.Path); // arr-releases is asked with Jellyfin paths, never arr paths
        Assert.Null(s.TierSkipMessage);
    }

    [Fact]
    public async Task SnapshotMovie_ByTmdbIdAndImdbId()
    {
        var f = new Fixture(FakeArr.Seeded());
        Assert.Equal(3, (await f.Client.SnapshotAsync(ArrTarget.Movie("/media/movies/Heat (1995)/x.mkv", tmdbId: 949))).Movie!.MovieId);
        Assert.Equal(3, (await f.Client.SnapshotAsync(ArrTarget.Movie("/media/movies/Moved/x.mkv", imdbId: "TT0113277"))).Movie!.MovieId);
    }

    [Fact]
    public async Task SnapshotEpisodes_MixedMonitoredAndMultiEpisodeFile()
    {
        var f = new Fixture(FakeArr.Seeded());
        var s = await f.Client.SnapshotAsync(ArrTarget.EpisodeFiles([Ep1, Ep23, Ep4]));

        Assert.True(s.Captured);
        Assert.Equal(7, s.Series!.SeriesId);
        Assert.Equal(new[] { 101, 102, 103, 104 }, s.Series.Episodes.Select(e => e.EpisodeId));
        Assert.Equal(new[] { true, true, true, false }, s.Series.Episodes.Select(e => e.Monitored));
        Assert.Equal(71, s.Series.Episodes[1].EpisodeFileId);
        Assert.Equal(71, s.Series.Episodes[2].EpisodeFileId);
        Assert.Equal(3, s.Series.Files.Count);
        Assert.Equal(new[] { "HDR" }, s.Series.Files.Single(x => x.FileId == 71).CustomFormats);
        Assert.Equal(3, s.Tiers.Count);
    }

    [Fact]
    public async Task SnapshotEpisodes_ByTvdbAndNumbers()
    {
        var f = new Fixture(FakeArr.Seeded());
        var s = await f.Client.SnapshotAsync(ArrTarget.EpisodeFiles([], 123, [new ArrEpisodeRef(1, 5)]));
        Assert.Equal(105, Assert.Single(s.Series!.Episodes).EpisodeId);
        Assert.Null(s.Series.Episodes[0].EpisodeFileId);
    }

    [Fact]
    public async Task Unmonitor_SendsOnlyArchivedEpisodeIds_AndNeverTouchesSeries()
    {
        var arr = FakeArr.Seeded();
        var f = new Fixture(arr);
        var s = await f.Client.SnapshotAsync(ArrTarget.EpisodeFiles([Ep1]));
        var r = await f.Client.UnmonitorAsync(s);

        Assert.Equal(ArrOutcome.Done, r.Outcome);
        Assert.True(r.Snapshot.Unmonitored);
        var w = Assert.Single(arr.Writes);
        Assert.Equal("sonarr/api/v3/episode/monitor", w.Path);
        Assert.Equal(new[] { 101 }, w.Body!["episodeIds"]!.AsArray().Select(x => x!.GetValue<int>()));
        Assert.False(w.Body["monitored"]!.GetValue<bool>());
        Assert.False(arr.Episode(101)["monitored"]!.GetValue<bool>());
        Assert.True(arr.Episode(102)["monitored"]!.GetValue<bool>());
        Assert.True(arr.SeriesNode(7)["monitored"]!.GetValue<bool>());
        Assert.DoesNotContain(arr.Requests, x => x.Path.Contains("/series") && x.Method != "GET");

        // idempotent
        Assert.Equal(ArrOutcome.Done, (await f.Client.UnmonitorAsync(r.Snapshot)).Outcome);
        Assert.False(arr.Episode(101)["monitored"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Unmonitor_Movie_UsesEditor()
    {
        var arr = FakeArr.Seeded();
        var f = new Fixture(arr);
        var s = await f.Client.SnapshotAsync(ArrTarget.Movie(Movie));
        await f.Client.UnmonitorAsync(s);
        var w = Assert.Single(arr.Writes);
        Assert.Equal("radarr/api/v3/movie/editor", w.Path);
        Assert.False(arr.Movies[0]!["monitored"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Restore_ReappliesPriorStates_KeepsPreviouslyUnmonitored_OneRescan_Verifies()
    {
        var arr = FakeArr.Seeded();
        var f = new Fixture(arr);
        var s = await f.Client.SnapshotAsync(ArrTarget.EpisodeFiles([Ep1, Ep4]));
        var un = await f.Client.UnmonitorAsync(s);

        // the arr's folder rescan dropped the file records after the swap
        foreach (var id in new[] { 101, 104 })
        {
            arr.Episode(id)["episodeFileId"] = 0;
            arr.Episode(id)["hasFile"] = false;
        }

        arr.OnRescan = _ =>
        {
            arr.Episode(101)["episodeFileId"] = 70;
            arr.Episode(104)["episodeFileId"] = 72;
        };

        arr.Requests.Clear();
        var r = await f.Client.RestoreAsync(un.Snapshot);

        Assert.Equal(ArrOutcome.Done, r.Outcome);
        Assert.True(r.Rescanned);
        Assert.True(r.Verified);
        Assert.Empty(r.Problems);
        Assert.True(arr.Episode(101)["monitored"]!.GetValue<bool>());
        Assert.False(arr.Episode(104)["monitored"]!.GetValue<bool>()); // was unmonitored before archiving
        var rescan = Assert.Single(arr.Writes, x => x.Path.EndsWith("/command", StringComparison.Ordinal));
        Assert.Equal("RescanSeries", rescan.Body!["name"]!.GetValue<string>());
        Assert.Equal(7, rescan.Body["seriesId"]!.GetValue<int>());
        Assert.DoesNotContain(arr.Requests, x => x.Path.Contains("/series/") && x.Method != "GET");
    }

    [Fact]
    public async Task Restore_ReportsNotReimportedFile()
    {
        var arr = FakeArr.Seeded();
        var f = new Fixture(arr);
        var s = await f.Client.SnapshotAsync(ArrTarget.EpisodeFiles([Ep1]));
        arr.Episode(101)["episodeFileId"] = 0;
        var r = await f.Client.RestoreAsync(s);
        Assert.Equal(ArrOutcome.Done, r.Outcome);
        Assert.False(r.Verified);
        Assert.Single(r.Problems);
    }

    [Fact]
    public async Task Restore_Movie_RescansMovieOnce()
    {
        var arr = FakeArr.Seeded();
        var f = new Fixture(arr);
        var s = await f.Client.SnapshotAsync(ArrTarget.Movie(Movie));
        var un = await f.Client.UnmonitorAsync(s);
        arr.Requests.Clear();
        var r = await f.Client.RestoreAsync(un.Snapshot);
        Assert.True(r.Verified);
        Assert.True(arr.Movies[0]!["monitored"]!.GetValue<bool>());
        var cmd = Assert.Single(arr.Writes, x => x.Path.EndsWith("/command", StringComparison.Ordinal));
        Assert.Equal("RescanMovie", cmd.Body!["name"]!.GetValue<string>());
        Assert.Equal(3, cmd.Body["movieId"]!.GetValue<int>());
    }

    [Fact]
    public async Task Resolve_MapsPathsToArrRecords()
    {
        var f = new Fixture(FakeArr.Seeded());
        var e = await f.Client.ResolveAsync(Ep23);
        Assert.Equal(ArrServiceKind.Sonarr, e!.Service);
        Assert.Equal(7, e.SeriesId);
        Assert.Equal(71, e.FileId);
        Assert.Equal(new[] { 102, 103 }, e.EpisodeIds);
        Assert.Equal("Season 01/Show - S01E02-E03.mkv", e.RelativePath);
        Assert.Equal("/tv/Show (2020)", e.ArrPath);

        var m = await f.Client.ResolveAsync(Movie);
        Assert.Equal(3, m!.MovieId);
        Assert.Equal(30, m.FileId);
        Assert.Equal("Heat (1995) Bluray-1080p.mkv", m.RelativePath);

        Assert.Null(await f.Client.ResolveAsync("/media/series/Unknown/Season 01/x.mkv"));
    }

    [Fact]
    public async Task ArrUnreachable_SnapshotIsSkipped_ThenOperationsSkip()
    {
        var arr = FakeArr.Seeded();
        arr.Down = true;
        var f = new Fixture(arr);
        var s = await f.Client.SnapshotAsync(ArrTarget.EpisodeFiles([Ep1]));
        Assert.False(s.Captured);
        Assert.Equal(ArrSkipReason.Unreachable, s.SkipReason);
        Assert.NotNull(s.Target);
        Assert.Equal(ArrSkipReason.NoSnapshot, (await f.Client.UnmonitorAsync(s)).Reason);
        Assert.Equal(ArrSkipReason.NoSnapshot, (await f.Client.RestoreAsync(s)).Reason);

        // retry with the kept target once the arr is back
        arr.Down = false;
        Assert.True((await f.Client.SnapshotAsync(s.Target!)).Captured);
    }

    [Fact]
    public async Task ArrDownDuringUnmonitor_ReturnsSkipped()
    {
        var arr = FakeArr.Seeded();
        var f = new Fixture(arr);
        var s = await f.Client.SnapshotAsync(ArrTarget.Movie(Movie));
        arr.Down = true;
        var r = await f.Client.UnmonitorAsync(s);
        Assert.Equal(ArrOutcome.Skipped, r.Outcome);
        Assert.Equal(ArrSkipReason.Unreachable, r.Reason);
        Assert.False(r.Snapshot.Unmonitored);
    }

    [Fact]
    public async Task Unconfigured_SnapshotIsSkipped_WithoutAnyRequest()
    {
        var arr = FakeArr.Seeded();
        var f = new Fixture(arr, sonarrConfigured: false);
        var s = await f.Client.SnapshotAsync(ArrTarget.EpisodeFiles([Ep1]));
        Assert.Equal(ArrSkipReason.Unconfigured, s.SkipReason);
        Assert.Empty(arr.Requests);
    }

    [Fact]
    public async Task UnknownFile_AndUnmappedPath_AreSkipped()
    {
        var f = new Fixture(FakeArr.Seeded());
        Assert.Equal(ArrSkipReason.NotInArr, (await f.Client.SnapshotAsync(ArrTarget.Movie("/media/movies/Nope/x.mkv"))).SkipReason);
        Assert.Equal(ArrSkipReason.PathNotMapped, (await f.Client.SnapshotAsync(ArrTarget.Movie("/elsewhere/x.mkv"))).SkipReason);
    }

    [Fact]
    public async Task ReleasesTier_SkippedWhenNotConfiguredOrDown_SnapshotStillCaptured()
    {
        var f = new Fixture(FakeArr.Seeded(), releases: false);
        var s = await f.Client.SnapshotAsync(ArrTarget.Movie(Movie));
        Assert.True(s.Captured);
        Assert.Empty(s.Tiers);
        Assert.Contains("not configured", s.TierSkipMessage);
        Assert.DoesNotContain(f.Arr.Requests, r => r.Path.StartsWith("releases", StringComparison.Ordinal));

        var arr = FakeArr.Seeded();
        arr.ReleasesDown = true;
        var s2 = await new Fixture(arr).Client.SnapshotAsync(ArrTarget.Movie(Movie));
        Assert.True(s2.Captured);
        Assert.Empty(s2.Tiers);
        Assert.NotNull(s2.TierSkipMessage);
    }

    [Fact]
    public async Task LtsPath_IsRefused_AndNothingIsSent()
    {
        var arr = FakeArr.Seeded();
        var f = new Fixture(arr);
        await Assert.ThrowsAsync<ArrLtsPathException>(() => f.Client.SnapshotAsync(ArrTarget.Movie("/lts/movies/Heat (1995)/x.mkv")));
        await Assert.ThrowsAsync<ArrLtsPathException>(() => f.Client.ResolveAsync("/lts/series/Show/x.mkv"));
        Assert.Empty(arr.Requests);
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        var f = new Fixture(FakeArr.Seeded());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Client.SnapshotAsync(ArrTarget.Movie(Movie), cts.Token));
    }

    [Fact]
    public async Task SnapshotJson_RoundTrips_AndToleratesGarbage()
    {
        var f = new Fixture(FakeArr.Seeded());
        var s = await f.Client.SnapshotAsync(ArrTarget.EpisodeFiles([Ep1, Ep23]));
        var json = ArrSnapshotJson.Serialize(s);
        var back = ArrSnapshotJson.Deserialize(json)!;
        Assert.True(back.Captured);
        Assert.Equal(s.Series!.Episodes, back.Series!.Episodes);
        Assert.Equal(s.Tiers.Count, back.Tiers.Count);
        Assert.Equal(ArrServiceKind.Sonarr, back.Target!.Service);
        Assert.Null(ArrSnapshotJson.Deserialize(null));
        Assert.Null(ArrSnapshotJson.Deserialize("{not json"));
        Assert.Equal(ArrSkipReason.Unreachable, ArrSnapshotJson.Deserialize(ArrSnapshotJson.Serialize(
            new ArrSnapshot { SkipReason = ArrSkipReason.Unreachable }))!.SkipReason);
    }
}

public class ArrPathMapTests
{
    private static ArrPathMapper Mapper(string? lts = "/lts", ArrPathMapOptions? o = null)
        => new(() => o ?? new ArrPathMapOptions(), new ArrLtsGuard(() => lts));

    [Fact]
    public void Defaults_MapComposeMounts()
    {
        var m = Mapper();
        Assert.Equal("/tv/Show/S01/a.mkv", m.ToArr(ArrServiceKind.Sonarr, "/media/series/Show/S01/a.mkv"));
        Assert.Equal("/movies/Heat/a.mkv", m.ToArr(ArrServiceKind.Radarr, "/media/movies/Heat/a.mkv"));
        Assert.Equal("/media/series/Show", m.ToJellyfin(ArrServiceKind.Sonarr, "/tv/Show/"));
        Assert.Equal(ArrServiceKind.Sonarr, m.DetectService("/media/series/x"));
        Assert.Equal(ArrServiceKind.Radarr, m.DetectService("/media/movies/x"));
        Assert.Null(m.DetectService("/media/music/x"));
    }

    [Fact]
    public void PrefixMatchesWholeSegments_AndLongestWins()
    {
        var o = new ArrPathMapOptions
        {
            Sonarr = [new("/media", "/data"), new("/media/series", "/tv"), new("/media/anime", "/anime")],
        };
        var m = Mapper(null, o);
        Assert.Equal("/tv/a", m.ToArr(ArrServiceKind.Sonarr, "/media/series/a"));
        Assert.Equal("/data/seriesX/a", m.ToArr(ArrServiceKind.Sonarr, "/media/seriesX/a"));
        Assert.Equal("/anime", m.ToArr(ArrServiceKind.Sonarr, "/media/anime"));
        Assert.Throws<ArrPathNotMappedException>(() => m.ToArr(ArrServiceKind.Sonarr, "/other/a"));
    }

    [Fact]
    public void LtsGuard_BlocksRootAndChildren_NotSiblings()
    {
        var g = new ArrLtsGuard(() => "/mnt/lts/");
        Assert.Throws<ArrLtsPathException>(() => g.Ensure("/mnt/lts"));
        Assert.Throws<ArrLtsPathException>(() => g.Ensure("/mnt/lts/movies/a.mkv"));
        g.Ensure("/mnt/lts2/a.mkv");
        new ArrLtsGuard(() => null).Ensure("/mnt/lts/a.mkv");
    }

    [Fact]
    public void LtsGuard_AlsoChecksTheMappedResult()
    {
        var o = new ArrPathMapOptions { Radarr = [new("/media/movies", "/lts/movies")] };
        Assert.Throws<ArrLtsPathException>(() => Mapper("/lts", o).ToArr(ArrServiceKind.Radarr, "/media/movies/a.mkv"));
    }
}
