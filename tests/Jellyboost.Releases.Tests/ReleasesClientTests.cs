using Jellyboost.Grab;
using Jellyboost.Grab.Tests;
using Jellyboost.Releases;
using Xunit;

namespace Jellyboost.Releases.Tests;

public class ReleasesClientTests
{
    private const string A = "/media/movies/A/A.mkv";

    [Fact]
    public async Task Lookup_SendsBearerTokenAndPaths_AndGivesTheFileItsTitleTierAndWalk()
    {
        var fake = new FakeGrab();
        fake.AddMovie(5, 603, "The A", path: A, tier: 4, language: "french");
        fake.Downloads.Add(Make.Upgrade(9, 5));
        fake.Downloads.Add(new GrabDownload { Id = 10, TitleId = 5, Purpose = "donor", State = "downloading" }); // a donor is not a search for a better version

        var items = await Make.Client(fake).LookupAsync([A, "/media/movies/B/B.mkv"], default);

        var lookup = Assert.Single(fake.Requests, r => r.Path == "/lookup");
        Assert.Equal("Bearer " + FakeGrab.Token, lookup.Auth);
        Assert.Contains("/media/movies/A/A.mkv", lookup.Body);
        var i = Assert.Single(items); // the unknown path has no item
        Assert.Equal(("movie", 500, 4, 4, "The A", "french", A), (i.Kind, i.Id, i.Tier, i.EffectiveTier, i.Title, i.OriginalLanguage, i.Path));
        Assert.True(i.Walk!.IsActive);
        Assert.Equal((9, "downloading", 12.5, 4), (i.Walk.Id, i.Walk.Status, i.Walk.Progress, i.Walk.StartTier));
        Assert.Contains("T1", i.Walk.Message);
    }

    [Fact]
    public async Task Lookup_TakesGrabsEffectiveTier_WhenNoFrenchDubExists()
    {
        var fake = new FakeGrab();
        fake.AddMovie(5, 603, "The A", path: A, tier: 3);
        var file = fake.Files[5].Single();
        fake.LookupFor = paths => [new GrabLookupItem { Path = A, TitleId = 5, FileId = file.Id, Tier = 3, TierLabel = "T3", EffectiveTier = 1 }];

        var i = Assert.Single(await Make.Client(fake).LookupAsync([A], default));

        Assert.Equal((3, 1), (i.Tier, i.EffectiveTier)); // the best that exists: nothing to offer
    }

    [Fact]
    public async Task Lookup_Episode_NamesTheSeriesSeasonAndEpisode_AndOnlyItsOwnDownloadIsItsWalk()
    {
        var fake = new FakeGrab();
        var show = fake.AddSeries(3, 77, "Show", 1, 2, pathOf: (s, e) => $"/media/series/Show/S{s}E{e}.mkv");
        fake.Downloads.Add(Make.Upgrade(9, 3, "queued", 0, show.Episodes.Items[1].Id));

        var items = await Make.Client(fake).LookupAsync(["/media/series/Show/S1E1.mkv", "/media/series/Show/S1E2.mkv"], default);

        Assert.Equal(["series", "series"], items.Select(i => i.Kind));
        Assert.Equal(("Show", 1, 1, "E1"), (items[0].SeriesTitle, items[0].Season, items[0].Episode, items[0].Title));
        Assert.Null(items[0].Walk);
        Assert.Equal("queued", items[1].Walk!.Status);
    }

    [Fact]
    public async Task WalkStatus_FollowsTheStateOfTheDownload()
    {
        var fake = new FakeGrab();
        fake.AddMovie(5, 603, "The A", path: A, tier: 4);
        var client = Make.Client(fake);

        foreach (var (state, expected) in new[] { ("queued", "queued"), ("downloading", "downloading"), ("completed", "verifying"), ("importing", "importing") })
        {
            fake.Downloads.Clear();
            fake.Downloads.Add(Make.Upgrade(9, 5, state));
            var walk = (await client.LookupAsync([A], default)).Single().Walk!;
            Assert.Equal(expected, walk.Status);
            Assert.True(walk.IsActive);
        }

        fake.Downloads.Clear();
        fake.Downloads.Add(Make.Upgrade(9, 5, "imported"));
        Assert.Null((await client.LookupAsync([A], default)).Single().Walk);
    }

    [Fact]
    public async Task NoConnection_IsNotConfigured_AndNothingIsSent()
    {
        var fake = new FakeGrab();

        var e = await Assert.ThrowsAsync<GrabException>(() => Make.Client(fake, new FixedConnection { Connection = null }).LookupAsync([A], default));

        Assert.Equal(GrabFailure.NotConfigured, e.Failure);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task StartSearches_OnePathAlwaysAsks_AnUpgradeNeverADownload()
    {
        var fake = new FakeGrab();
        fake.AddMovie(5, 603, "The A", path: A, tier: 2);

        var summary = await Make.Client(fake).StartSearchesAsync([A], default);

        Assert.Equal((1, 0, 0), (summary.Started, summary.AlreadyRunning, summary.NothingBetter));
        var ask = Assert.Single(fake.Requests, r => r.Path == "/titles/5/upgrade");
        Assert.Equal("{}", ask.Body);
        Assert.DoesNotContain(fake.Requests, r => r.Path.EndsWith("/search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartSearches_GrabAnsweringNothingBelowTier1_IsNothingBetter()
    {
        var fake = new FakeGrab();
        fake.AddMovie(5, 603, "The A", path: A, tier: 1);

        var summary = await Make.Client(fake).StartSearchesAsync([A], default);

        Assert.Equal((0, 0, 1), (summary.Started, summary.AlreadyRunning, summary.NothingBetter));
    }

    [Fact]
    public async Task StartSearches_ADownloadThatIsRunningIsNotSearchedAgain_AndNothingBetterIsCounted()
    {
        var fake = new FakeGrab();
        fake.AddMovie(5, 603, "The A", path: A, tier: 4);
        fake.AddMovie(6, 604, "The B", path: "/media/movies/B/B.mkv", tier: 4);
        fake.Downloads.Add(Make.Upgrade(9, 5));
        fake.UpgradeItems = 0;

        var summary = await Make.Client(fake).StartSearchesAsync([A, "/media/movies/B/B.mkv"], default);

        Assert.Equal((0, 1, 1), (summary.Started, summary.AlreadyRunning, summary.NothingBetter));
        Assert.Equal("/titles/6/upgrade", Assert.Single(fake.Requests, r => r.Path.EndsWith("/upgrade", StringComparison.Ordinal)).Path);
    }

    [Fact]
    public async Task StartSearches_SeveralFiles_OnlyThoseBelowTheBestTier_AnEpisodeAloneOrASeasonTogether()
    {
        var fake = new FakeGrab();
        var files = new[] { "S1E1", "S1E2", "S1E3", "S2E1" };
        var show = fake.AddSeries(3, 77, "Show", 2, 3, pathOf: (s, e) => files.Contains($"S{s}E{e}") ? $"/media/series/Show/S{s}E{e}.mkv" : null);
        show.Episodes.Items.Single(e => e.Season == 1 && e.Episode == 1).File!.Tier = 1; // already the best

        var summary = await Make.Client(fake).StartSearchesAsync(files.Select(f => $"/media/series/Show/{f}.mkv").ToList(), default);

        var bodies = fake.Requests.Where(r => r.Path == "/titles/3/upgrade").Select(r => r.Body).ToList();
        Assert.Equal(2, summary.Started);
        Assert.Equal(["{\"season\":1}", "{\"season\":2,\"episode\":1}"], bodies);
        Assert.DoesNotContain(fake.Requests, r => r.Path.EndsWith("/search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartSearches_UnknownFile_IsNotFound()
    {
        var e = await Assert.ThrowsAsync<GrabException>(() => Make.Client(new FakeGrab()).StartSearchesAsync([A], default));

        Assert.Equal(GrabFailure.NotFound, e.Failure);
    }

    [Fact]
    public async Task CancelWalk_RemovesTheDownload_AndMapsNotFoundToFalse()
    {
        var fake = new FakeGrab();
        fake.Downloads.Add(Make.Upgrade(3, 5));
        var c = Make.Client(fake);

        Assert.True(await c.CancelWalkAsync(3, default));
        Assert.False(await c.CancelWalkAsync(8, default));

        Assert.Equal("DELETE /downloads/3", fake.Requests[0].Route);
        Assert.Empty(fake.Downloads);
    }

    [Fact]
    public async Task Revert_PutsTheReplacedFileBack_Movie()
    {
        var fake = new FakeGrab();
        fake.AddMovie(5, 603, "The A", path: A, tier: 1);
        fake.Files[5].Add(new GrabFileSummary { Id = 40, Path = "/media/movies/A/old.mkv", State = "replaced" });
        fake.Files[5].Add(new GrabFileSummary { Id = 41, Path = "/media/movies/A/older.mkv", State = "replaced" });

        var done = await Make.Client(fake).RevertAsync([A], "dub", "user-1", default);

        var back = Assert.Single(done);
        Assert.Equal((41, "dub", "reverted", null), (back.Id, back.Kind, back.Status, back.Lang)); // the one replaced last: the newest of the replaced files
        Assert.Single(fake.Requests, r => r.Route == "POST /files/41/restore");
    }

    [Fact]
    public async Task Revert_Series_PairsTheReplacedFileWithItsEpisode_OrDoesNothing()
    {
        var fake = new FakeGrab();
        var show = fake.AddSeries(3, 77, "Show", 1, 2, pathOf: (s, e) => $"/media/series/Show/S{s}E{e}.mkv");
        var ep1 = show.Episodes.Items[0];
        var ep2 = show.Episodes.Items[1];
        fake.Files[3].Add(new GrabFileSummary { Id = 90, Path = "/old/e2.mkv", State = "replaced", EpisodeId = ep2.Id });
        fake.Files[3].Add(new GrabFileSummary { Id = 91, Path = "/old/nobody.mkv", State = "replaced" }); // the service does not say whose it was
        var client = Make.Client(fake);

        Assert.Empty(await client.RevertAsync(["/media/series/Show/S1E1.mkv"], null, null, default)); // episode 1 replaced nothing
        var done = await client.RevertAsync(["/media/series/Show/S1E2.mkv"], null, null, default);

        Assert.Equal(90, Assert.Single(done).Id);
        Assert.Equal("file", done[0].Kind);
        Assert.Single(fake.Requests, r => r.Path.EndsWith("/restore", StringComparison.Ordinal));
        Assert.Equal(ep1.Id + 1, ep2.Id);
    }

    [Fact]
    public async Task Revert_NothingReplaced_IsEmpty()
    {
        var fake = new FakeGrab();
        fake.AddMovie(5, 603, "The A", path: A, tier: 1);

        Assert.Empty(await Make.Client(fake).RevertAsync([A], null, null, default));
        Assert.DoesNotContain(fake.Requests, r => r.Path.EndsWith("/restore", StringComparison.Ordinal));
    }
}
