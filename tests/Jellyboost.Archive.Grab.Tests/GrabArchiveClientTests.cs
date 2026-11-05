using Jellyboost.Archive.Grab;
using Jellyboost.Grab;
using Jellyboost.Grab.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyboost.Archive.Grab.Tests;

/// <summary>The archive's view of jellyboost-grab, over the real <see cref="GrabClient"/> and the shared <see cref="FakeGrab"/>.</summary>
public class GrabArchiveClientTests
{
    private const string Ep1 = "/media/series/Show (2020)/Season 01/Show - S01E01.mkv";
    private const string Ep23 = "/media/series/Show (2020)/Season 01/Show - S01E02-E03.mkv";
    private const string Ep4 = "/media/series/Show (2020)/Season 01/Show - S01E04.mkv";
    private const string Movie = "/media/movies/Heat (1995)/Heat (1995) Bluray-1080p.mkv";

    private sealed class Fixture
    {
        public Fixture(bool configured = true)
        {
            Fake = Seeded();
            var guard = new GrabLtsGuard(() => "/lts");
            var client = new GrabClient(Fake, new StaticGrabConnectionProvider(configured ? new GrabConnection(FakeGrab.Url, FakeGrab.Token) : null), NullLogger<GrabClient>.Instance, guard);
            Client = new GrabArchiveClient(client, new GrabArchiveOptions(), NullLogger<GrabArchiveClient>.Instance, guard);
        }

        public FakeGrab Fake { get; }

        public GrabArchiveClient Client { get; }

        public GrabEpisode Episode(int id) => Fake.Titles.Single(t => t.Id == 7).Episodes.Items.Single(e => e.Id == id);

        /// <summary>Heat (movie 3, tmdb 949); Show (series 7, tmdb 123): S01E01 file 70, S01E02-E03 one file 71, S01E04 file 72 (not wanted), S01E05 wanted, no file.</summary>
        private static FakeGrab Seeded()
        {
            var f = new FakeGrab();
            f.AddMovie(3, 949, "Heat", path: Movie, tier: 2);
            f.Titles[0].Tier = 2;
            var show = f.AddSeries(7, 123, "Show", 1, 5, wanted: true, language: "french");
            var eps = show.Episodes.Items;
            var shared = new GrabFileSummary { Id = 71, Path = Ep23, Tier = 3, TierLabel = "T3", State = "current", EpisodeId = eps[1].Id };
            eps[0].File = new GrabFileSummary { Id = 70, Path = Ep1, Tier = 1, TierLabel = "T1", State = "current", EpisodeId = eps[0].Id };
            eps[1].File = shared;
            eps[2].File = shared;
            eps[3].File = new GrabFileSummary { Id = 72, Path = Ep4, Tier = 2, TierLabel = "T2", State = "current", EpisodeId = eps[3].Id };
            eps[3].Wanted = false;
            f.Files[7] = [eps[0].File!, shared, eps[3].File!];
            f.Refresh(show);
            f.Titles.Add(new GrabTitle { Id = 8, Kind = "series", TmdbId = 456, Name = "Other" });
            return f;
        }
    }

    [Fact]
    public async Task SnapshotMovie_RecordsTheTitleItsFileAndTheTier()
    {
        var f = new Fixture();

        var s = await f.Client.SnapshotAsync(GrabTarget.Movie(Movie));

        Assert.True(s.Captured);
        Assert.Equal(GrabSnapshot.CurrentVersion, s.Version);
        Assert.Equal((3, "movie", 949, true), (s.Title!.TitleId, s.Title.Kind, s.Title.TmdbId, s.Title.TitleWanted));
        var file = Assert.Single(s.Title.Files);
        Assert.Equal((300, Movie, 2), (file.FileId, file.Path, file.Tier));
        var tier = Assert.Single(s.Tiers);
        Assert.Equal(("T2", Movie, 3), (tier.TierLabel, tier.Path, tier.TitleId)); // jellyboost-grab is asked with Jellyfin paths
        Assert.Null(s.TierSkipMessage);
    }

    [Fact]
    public async Task SnapshotMovie_ByTmdbId_WhenThePathMoved()
    {
        var f = new Fixture();

        var s = await f.Client.SnapshotAsync(GrabTarget.Movie("/media/movies/Moved/x.mkv", tmdbId: 949));

        Assert.Equal(3, s.Title!.TitleId);
        Assert.Equal(300, Assert.Single(s.Title.Files).FileId); // the title's only current file
    }

    [Fact]
    public async Task SnapshotEpisodes_MixedWantedAndMultiEpisodeFile()
    {
        var f = new Fixture();

        var s = await f.Client.SnapshotAsync(GrabTarget.EpisodeFiles([Ep1, Ep23, Ep4]));

        Assert.True(s.Captured);
        Assert.Equal(7, s.Title!.TitleId);
        Assert.Equal(new[] { 1, 2, 3, 4 }, s.Title.Episodes.Select(e => e.Episode));
        Assert.Equal(new[] { true, true, true, false }, s.Title.Episodes.Select(e => e.Wanted));
        Assert.Equal(71, s.Title.Episodes[1].FileId);
        Assert.Equal(71, s.Title.Episodes[2].FileId); // both episodes of the shared file are recorded
        Assert.Equal(new[] { 70, 71, 72 }, s.Title.Files.Select(x => x.FileId));
        Assert.Equal(3, s.Tiers.Count);
    }

    [Fact]
    public async Task SnapshotEpisodes_ByTmdbAndNumbers()
    {
        var f = new Fixture();

        var s = await f.Client.SnapshotAsync(GrabTarget.EpisodeFiles([], 123, [new GrabEpisodeRef(1, 5)]));

        var e = Assert.Single(s.Title!.Episodes);
        Assert.Equal(5, e.Episode);
        Assert.Null(e.FileId);
        Assert.Empty(s.Title.Files);
    }

    [Fact]
    public async Task Unmonitor_SendsOnlyArchivedEpisodes_AndNeverTouchesTheTitle()
    {
        var f = new Fixture();
        var s = await f.Client.SnapshotAsync(GrabTarget.EpisodeFiles([Ep1]));
        var epId = s.Title!.Episodes.Single().EpisodeId;

        var r = await f.Client.UnmonitorAsync(s);

        Assert.Equal(GrabOutcome.Done, r.Outcome);
        Assert.True(r.Snapshot.Unmonitored);
        var patch = Assert.Single(f.Fake.Requests, x => x.Method == "PATCH");
        Assert.Equal("PATCH /titles/7", patch.Route);
        Assert.Equal("{\"episodes\":{\"" + epId + "\":false}}", patch.Body);
        Assert.False(f.Episode(epId).Wanted);
        Assert.True(f.Episode(epId + 1).Wanted);
        Assert.True(f.Fake.Titles.Single(t => t.Id == 7).Wanted);

        // idempotent
        Assert.Equal(GrabOutcome.Done, (await f.Client.UnmonitorAsync(r.Snapshot)).Outcome);
        Assert.False(f.Episode(epId).Wanted);
    }

    [Fact]
    public async Task Unmonitor_Movie_StopsWantingTheTitle()
    {
        var f = new Fixture();
        var s = await f.Client.SnapshotAsync(GrabTarget.Movie(Movie));

        await f.Client.UnmonitorAsync(s);

        var patch = Assert.Single(f.Fake.Requests, x => x.Method == "PATCH");
        Assert.Equal("""{"wanted":false}""", patch.Body);
        Assert.False(f.Fake.Titles.Single(t => t.Id == 3).Wanted);
    }

    [Fact]
    public async Task Prune_StopsWantingThenDeletesTheFiles_AndAMissingFileCountsAsDeleted()
    {
        var f = new Fixture();
        var s = await f.Client.SnapshotAsync(GrabTarget.EpisodeFiles([Ep1, Ep23]));
        f.Fake.Files[7].RemoveAll(x => x.Id == 70); // already gone from jellyboost-grab
        f.Fake.Reset();

        var r = await f.Client.PruneAsync(s, deleteFiles: true);

        Assert.Equal(GrabOutcome.Done, r.Outcome);
        Assert.Equal(["PATCH /titles/7", "DELETE /files/70", "DELETE /files/71"], f.Fake.Requests.Select(x => x.Route));
        Assert.Equal("deleted", f.Fake.Files[7].Single(x => x.Id == 71).State);

        // an archived title is only told to stop wanting: its files are not on the library disk
        f.Fake.Reset();
        var archived = await f.Client.PruneAsync(s, deleteFiles: false);
        Assert.Equal(GrabOutcome.Done, archived.Outcome);
        Assert.Equal(["PATCH /titles/7"], f.Fake.Requests.Select(x => x.Route));
    }

    [Fact]
    public async Task Restore_RescansFirst_VerifiesTheFiles_ThenReappliesThePriorStates()
    {
        var f = new Fixture();
        var s = await f.Client.SnapshotAsync(GrabTarget.EpisodeFiles([Ep1, Ep4]));
        var un = await f.Client.UnmonitorAsync(s);
        var show = f.Fake.Titles.Single(t => t.Id == 7);

        // the files went away with the archive, and the rescan finds them again
        var kept = show.Episodes.Items.Where(e => e.File is { Id: 70 or 72 }).ToDictionary(e => e.Id, e => e.File);
        foreach (var e in kept.Keys)
        {
            f.Episode(e).File = null;
        }

        f.Fake.OnRescan = _ =>
        {
            foreach (var (id, file) in kept)
            {
                f.Episode(id).File = file;
            }
        };
        f.Fake.Reset();

        var r = await f.Client.RestoreAsync(un.Snapshot);

        Assert.Equal(GrabOutcome.Done, r.Outcome);
        Assert.True(r.Rescanned);
        Assert.True(r.Verified);
        Assert.Empty(r.Problems);
        Assert.False(r.Snapshot.Unmonitored);
        Assert.True(f.Episode(s.Title!.Episodes[0].EpisodeId).Wanted);
        Assert.False(f.Episode(s.Title.Episodes[1].EpisodeId).Wanted); // was not wanted before archiving
        Assert.Equal(["POST /titles/7/rescan", "GET /titles/7", "PATCH /titles/7"], f.Fake.Requests.Select(x => x.Route)); // wanted again only once the files are there
        Assert.DoesNotContain(f.Fake.Requests, x => x.Body.Contains("\"wanted\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_ReportsAFileThatWasNotFoundAgain()
    {
        var f = new Fixture();
        var s = await f.Client.SnapshotAsync(GrabTarget.EpisodeFiles([Ep1]));
        f.Episode(s.Title!.Episodes.Single().EpisodeId).File = null;

        var r = await f.Client.RestoreAsync(s);

        Assert.Equal(GrabOutcome.Done, r.Outcome);
        Assert.False(r.Verified);
        Assert.Single(r.Problems);
    }

    [Fact]
    public async Task Restore_Movie_RescansOnce_AndWantsItAgain()
    {
        var f = new Fixture();
        var s = await f.Client.SnapshotAsync(GrabTarget.Movie(Movie));
        var un = await f.Client.UnmonitorAsync(s);
        f.Fake.Reset();

        var r = await f.Client.RestoreAsync(un.Snapshot);

        Assert.True(r.Verified);
        Assert.True(f.Fake.Titles.Single(t => t.Id == 3).Wanted);
        Assert.Single(f.Fake.Requests, x => x.Route == "POST /titles/3/rescan");
    }

    [Fact]
    public async Task GrabUnreachable_SnapshotIsSkipped_ThenOperationsSkip()
    {
        var f = new Fixture();
        f.Fake.Down = true;

        var s = await f.Client.SnapshotAsync(GrabTarget.EpisodeFiles([Ep1]));

        Assert.False(s.Captured);
        Assert.Equal(GrabSkipReason.Unreachable, s.SkipReason);
        Assert.NotNull(s.Target);
        Assert.Equal(GrabSkipReason.NoSnapshot, (await f.Client.UnmonitorAsync(s)).Reason);
        Assert.Equal(GrabSkipReason.NoSnapshot, (await f.Client.RestoreAsync(s)).Reason);

        // retry with the kept target once it is back
        f.Fake.Down = false;
        Assert.True((await f.Client.SnapshotAsync(s.Target!)).Captured);
    }

    [Fact]
    public async Task GrabDownDuringUnmonitor_ReturnsSkipped()
    {
        var f = new Fixture();
        var s = await f.Client.SnapshotAsync(GrabTarget.Movie(Movie));
        f.Fake.Down = true;

        var r = await f.Client.UnmonitorAsync(s);

        Assert.Equal(GrabOutcome.Skipped, r.Outcome);
        Assert.Equal(GrabSkipReason.Unreachable, r.Reason);
        Assert.False(r.Snapshot.Unmonitored);
    }

    [Fact]
    public async Task Unconfigured_SnapshotIsSkipped_WithoutAnyRequest()
    {
        var f = new Fixture(configured: false);

        var s = await f.Client.SnapshotAsync(GrabTarget.EpisodeFiles([Ep1]));

        Assert.Equal(GrabSkipReason.Unconfigured, s.SkipReason);
        Assert.Empty(f.Fake.Requests);
    }

    [Fact]
    public async Task UnknownFile_IsSkipped_NotInGrab()
    {
        var f = new Fixture();

        Assert.Equal(GrabSkipReason.NotInGrab, (await f.Client.SnapshotAsync(GrabTarget.Movie("/media/movies/Nope/x.mkv"))).SkipReason);
        Assert.Equal(GrabSkipReason.NotInGrab, (await f.Client.SnapshotAsync(GrabTarget.EpisodeFiles(["/media/series/Nope/x.mkv"]))).SkipReason);
    }

    [Fact]
    public async Task FilesOfTwoTitles_AreAmbiguous()
    {
        var f = new Fixture();

        var s = await f.Client.SnapshotAsync(GrabTarget.EpisodeFiles([Ep1, Movie]));

        Assert.Equal(GrabSkipReason.Ambiguous, s.SkipReason);
    }

    [Fact]
    public async Task TierLookup_CanBeSwitchedOff_SnapshotStillCaptured()
    {
        var f = new Fixture();
        var guard = new GrabLtsGuard(() => "/lts");
        var client = new GrabArchiveClient(
            new GrabClient(f.Fake, new StaticGrabConnectionProvider(new GrabConnection(FakeGrab.Url, FakeGrab.Token)), NullLogger<GrabClient>.Instance, guard),
            new GrabArchiveOptions { IncludeTier = false },
            NullLogger<GrabArchiveClient>.Instance,
            guard);

        var s = await client.SnapshotAsync(GrabTarget.Movie(Movie));

        Assert.True(s.Captured);
        Assert.Empty(s.Tiers);
        Assert.NotNull(s.TierSkipMessage);
    }

    [Fact]
    public async Task FindTitle_ByTmdbId_ThenByPath_ReportsTheOriginalLanguage()
    {
        var f = new Fixture();

        var byTmdb = await f.Client.FindTitleAsync(new GrabTitleQuery("series", 123, null));
        var byPath = await f.Client.FindTitleAsync(new GrabTitleQuery("movie", null, Movie));
        var unknown = await f.Client.FindTitleAsync(new GrabTitleQuery("movie", 1, "/media/movies/Nope.mkv"));

        Assert.Equal((7, "french"), (byTmdb!.Id, byTmdb.OriginalLanguage));
        Assert.Equal(("Heat", "english"), (byPath!.Name, byPath.OriginalLanguage));
        Assert.Null(unknown);

        f.Fake.Down = true;
        var e = await Assert.ThrowsAsync<GrabUnavailableException>(() => f.Client.FindTitleAsync(new GrabTitleQuery("movie", 949, null)));
        Assert.Equal(GrabSkipReason.Unreachable, e.Reason);
    }

    [Fact]
    public async Task RescanTitle_AsksOnce_AndNeverThrowsForAServiceThatIsDown()
    {
        var f = new Fixture();
        var asked = new List<int>();
        f.Fake.OnRescan = t => asked.Add(t.Id);

        Assert.True(await f.Client.RescanTitleAsync(new GrabTitleQuery("movie", 949, null)));
        Assert.False(await f.Client.RescanTitleAsync(new GrabTitleQuery("movie", 1, null)));
        f.Fake.Down = true;
        Assert.False(await f.Client.RescanTitleAsync(new GrabTitleQuery("movie", 949, null)));

        Assert.Equal([3], asked);
    }

    [Fact]
    public async Task LtsPath_IsRefused_AndNothingIsSent()
    {
        var f = new Fixture();

        await Assert.ThrowsAsync<GrabException>(() => f.Client.SnapshotAsync(GrabTarget.Movie("/lts/movies/Heat (1995)/x.mkv")));
        await Assert.ThrowsAsync<GrabException>(() => f.Client.FindTitleAsync(new GrabTitleQuery("movie", null, "/lts/movies/x.mkv")));
        Assert.Empty(f.Fake.Requests);
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        var f = new Fixture();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Client.SnapshotAsync(GrabTarget.Movie(Movie), cts.Token));
    }

    [Fact]
    public async Task SnapshotJson_RoundTrips_ToleratesGarbage_AndIgnoresTheOldRadarrSonarrShape()
    {
        var f = new Fixture();
        var s = await f.Client.SnapshotAsync(GrabTarget.EpisodeFiles([Ep1, Ep23]));

        var back = GrabSnapshotJson.Deserialize(GrabSnapshotJson.Serialize(s))!;

        Assert.True(back.Captured);
        Assert.Equal(s.Title!.Episodes, back.Title!.Episodes);
        Assert.Equal(s.Tiers.Count, back.Tiers.Count);
        Assert.Equal("series", back.Target!.Kind);
        Assert.Null(GrabSnapshotJson.Deserialize(null));
        Assert.Null(GrabSnapshotJson.Deserialize("{not json"));
        Assert.Equal(GrabSkipReason.Unreachable, GrabSnapshotJson.Deserialize(GrabSnapshotJson.Serialize(new GrabSnapshot { SkipReason = GrabSkipReason.Unreachable }))!.SkipReason);

        // what was recorded when Radarr and Sonarr were used holds their ids: it is not read
        Assert.Null(GrabSnapshotJson.Deserialize("""{"version":1,"captured":true,"unmonitored":true,"movie":{"movieId":3,"monitored":true}}"""));
    }
}
