using Jellyboost.Grab;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyboost.Grab.Tests;

public sealed class GrabClientTests
{
    private static GrabClient Client(FakeGrab fake, GrabConnection? connection = null, string? lts = "/lts")
        => new(fake, new StaticGrabConnectionProvider(connection ?? new GrabConnection(FakeGrab.Url, FakeGrab.Token)), NullLogger<GrabClient>.Instance, lts is null ? null : new GrabLtsGuard(() => lts));

    [Fact]
    public async Task Titles_AreListedAndFilteredByKindAndTmdbId()
    {
        var fake = new FakeGrab();
        fake.AddMovie(1, 603, "The Matrix", path: "/media/movies/Matrix/m.mkv");
        fake.AddMovie(2, 604, "Reloaded");
        fake.AddSeries(3, 603, "Same id", 1, 2, pathOf: (s, e) => $"/media/series/S/{s}{e}.mkv");

        var one = await Client(fake).GetTitlesAsync("movie", 603, null, default);

        var matrix = Assert.Single(one);
        Assert.Equal((1, "movie", true, 1), (matrix.Id, matrix.Kind, matrix.HasFile, matrix.Tier));
        var request = Assert.Single(fake.Requests);
        Assert.Equal("kind=movie&tmdb=603", request.Query);
        Assert.Equal("Bearer " + FakeGrab.Token, request.Auth);
        Assert.Equal(3, (await Client(fake).GetTitlesAsync(null, null, null, default)).Count);
        var series = Assert.Single(await Client(fake).GetTitlesAsync("series", null, null, default));
        Assert.Equal((2, 2, 0), (series.Episodes.Counts.Total, series.Episodes.Counts.OnDisk, series.Episodes.Counts.Wanted));
    }

    [Fact]
    public async Task Title_HasEpisodesSeasonsAndFiles_AndAnUnknownOneIsNull()
    {
        var fake = new FakeGrab();
        fake.AddSeries(3, 77, "Show", 2, 2, wanted: true, pathOf: (s, e) => s == 1 ? $"/media/series/Show/S{s}E{e}.mkv" : null);

        var title = await Client(fake).GetTitleAsync(3, default);

        Assert.Equal(4, title!.Episodes.Items.Count);
        Assert.Equal(4, title.Episodes.Counts.Total);
        Assert.Equal(2, title.Episodes.Counts.OnDisk);
        Assert.Equal([(1, 2, 2), (2, 2, 0)], title.Seasons.Select(s => (s.Season, s.Episodes, s.OnDisk)));
        Assert.True(title.Seasons[0].Complete);
        Assert.Null(await Client(fake).GetTitleAsync(99, default));
    }

    [Fact]
    public async Task RequestTitle_SendsKindTmdbSeasonsAndRequester()
    {
        var fake = new FakeGrab();

        var title = await Client(fake).RequestTitleAsync("series", 77, [3, 1, 3], "alice", null, default);

        var post = Assert.Single(fake.Requests);
        Assert.Equal("POST /titles", post.Route);
        Assert.Equal("""{"kind":"series","tmdbId":77,"seasons":[1,3],"requestedBy":"alice"}""", post.Body);
        Assert.True(title.Wanted);
        await Client(fake).RequestTitleAsync("movie", 5, null, null, false, default);
        Assert.Equal("""{"kind":"movie","tmdbId":5}""", fake.Requests[^1].Body);
        await Client(fake).RequestTitleAsync("series", 78, [2], null, false, default);
        Assert.Equal("""{"kind":"series","tmdbId":78,"seasons":[2],"follow":false}""", fake.Requests[^1].Body);
    }

    [Fact]
    public async Task Patch_SendsOnlyWhatChanges()
    {
        var fake = new FakeGrab();
        var title = fake.AddSeries(3, 77, "Show", 1, 2, wanted: true);
        var first = title.Episodes.Items[0].Id;

        var patched = await Client(fake).PatchTitleAsync(3, new GrabPatch { Episodes = new() { [first.ToString()] = false } }, default);

        Assert.Equal("{\"episodes\":{\"" + first + "\":false}}", fake.Requests[^1].Body);
        Assert.Equal("PATCH /titles/3", fake.Requests[^1].Route);
        Assert.False(patched.Episodes.Items[0].Wanted);
        Assert.True(patched.Episodes.Items[1].Wanted);
    }

    [Fact]
    public async Task Search_SaysWhatToSearchAndWhetherToDownload()
    {
        var fake = new FakeGrab();
        fake.AddMovie(1, 603, "The Matrix");

        var search = await Client(fake).SearchAsync(1, 2, 5, true, default);

        Assert.Equal("""{"season":2,"episode":5,"download":true}""", fake.Requests[^1].Body);
        Assert.True(search.Started);
        fake.SearchOutcome = "nothing-better";
        Assert.False((await Client(fake).SearchAsync(1, null, null, false, default)).Started);
        Assert.Equal("{}", fake.Requests[^1].Body);
    }

    [Fact]
    public async Task Files_Lookup_Rescan_Restore_Delete_AndDownloads()
    {
        var fake = new FakeGrab();
        fake.AddMovie(1, 603, "The Matrix", path: "/media/movies/M/m.mkv", tier: 3);
        fake.Downloads.Add(new GrabDownload { Id = 9, TitleId = 1, Purpose = "upgrade", State = "downloading", Size = 100, SizeLeft = 25, Eta = 90 });
        fake.Downloads.Add(new GrabDownload { Id = 10, TitleId = 1, Purpose = "upgrade", State = "imported" });
        var client = Client(fake);

        var files = await client.GetFilesAsync(1, default);
        var found = await client.LookupAsync(["/media/movies/M/m.mkv", "/media/movies/Unknown.mkv"], default);
        var active = await client.GetDownloadsAsync(true, null, default);

        Assert.Equal("/media/movies/M/m.mkv", Assert.Single(files).Path);
        var item = Assert.Single(found);
        Assert.Equal((1, 100, 3, true), (item.TitleId, item.FileId, item.Tier, item.Known));
        Assert.Equal(9, Assert.Single(active).Id);
        Assert.Equal(0.75, active[0].Fraction, 3);
        Assert.Equal("state=active", fake.Requests[^1].Query);
        Assert.True(await client.RescanAsync(1, default));
        Assert.False(await client.RescanAsync(99, default));
        Assert.True(await client.RestoreFileAsync(100, default));
        Assert.True(await client.DeleteFileAsync(100, default));
        Assert.False(await client.DeleteFileAsync(555, default));
        Assert.True(await client.CancelDownloadAsync(9, true, default));
        Assert.Equal("DELETE /downloads/9", fake.Requests[^1].Route);
        Assert.Equal("blocklist=1", fake.Requests[^1].Query);
        Assert.False(await client.CancelDownloadAsync(9, false, default));
    }

    [Fact]
    public void DownloadFractionComesFromTheSizes_ElseFromThePercentage()
    {
        Assert.Equal(0.25, new GrabDownload { Size = 1000, SizeLeft = 750, Progress = 99 }.Fraction, 3);
        Assert.Equal(0.5, new GrabDownload { Progress = 50 }.Fraction, 3);
        Assert.Equal(1, new GrabDownload { Size = 10, SizeLeft = -5 }.Fraction, 3);
        Assert.Equal(0, new GrabDownload().Fraction, 3);
    }

    [Fact]
    public async Task Health_NeedsNoToken()
    {
        var fake = new FakeGrab();
        fake.AddMovie(1, 603, "The Matrix");

        var health = await Client(fake, new GrabConnection(FakeGrab.Url, null)).GetHealthAsync(default);

        Assert.True(health.Ok);
        Assert.Equal(1, health.Titles);
        Assert.Null(Assert.Single(fake.Requests).Auth);
    }

    [Fact]
    public async Task NoConnection_IsNotConfigured_AndNothingIsSent()
    {
        var fake = new FakeGrab();
        var client = new GrabClient(fake, new StaticGrabConnectionProvider(null), NullLogger<GrabClient>.Instance);

        var e = await Assert.ThrowsAsync<GrabException>(() => client.GetTitlesAsync(null, null, null, default));

        Assert.False(client.IsConfigured);
        Assert.Equal(GrabFailure.NotConfigured, e.Failure);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task WrongToken_IsUnauthorized_AndTheMessageNeverCarriesIt()
    {
        var fake = new FakeGrab();

        var e = await Assert.ThrowsAsync<GrabException>(() => Client(fake, new GrabConnection(FakeGrab.Url, "other-token")).GetTitlesAsync(null, null, null, default));

        Assert.Equal(GrabFailure.Unauthorized, e.Failure);
        Assert.DoesNotContain("other-token", e.Message);
    }

    [Fact]
    public async Task ConnectionFailure_IsUnreachable_AndTheMessageNeverCarriesTheToken()
    {
        var fake = new FakeGrab { Down = true };

        var e = await Assert.ThrowsAsync<GrabException>(() => Client(fake).GetTitlesAsync(null, null, null, default));

        Assert.Equal(GrabFailure.Unreachable, e.Failure);
        Assert.DoesNotContain(FakeGrab.Token, e.Message);
    }

    [Fact]
    public async Task Errors_AreMapped()
    {
        var fake = new FakeGrab();
        fake.AddMovie(1, 603, "The Matrix");
        var client = Client(fake);

        var missing = await Assert.ThrowsAsync<GrabException>(() => client.PatchTitleAsync(99, new GrabPatch { Wanted = true }, default));

        Assert.Equal(GrabFailure.NotFound, missing.Failure);
    }

    [Fact]
    public async Task APathUnderLts_IsNeverSent()
    {
        var fake = new FakeGrab();

        var e = await Assert.ThrowsAsync<GrabException>(() => Client(fake).LookupAsync(["/media/movies/a.mkv", "/lts/movies/b.mkv"], default));

        Assert.Equal(GrabFailure.LtsPath, e.Failure);
        Assert.Empty(fake.Requests);
        await Client(fake, lts: null).LookupAsync(["/lts/movies/b.mkv"], default);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public void LtsGuard_RefusesTheRootAndEverythingBelowIt_ButNotASiblingWithTheSamePrefix()
    {
        var g = new GrabLtsGuard(() => "/mnt/lts/");

        Assert.Throws<GrabException>(() => g.Ensure("/mnt/lts"));
        Assert.Throws<GrabException>(() => g.Ensure("/mnt/lts/a.mkv"));
        Assert.Throws<GrabException>(() => g.Ensure("\\mnt\\lts\\a.mkv"));
        g.Ensure("/mnt/lts-other/a.mkv");
        g.Ensure("/mnt/sts/a.mkv");
        new GrabLtsGuard(() => null).Ensure("/mnt/lts/a.mkv");
        new GrabLtsGuard(() => " ").Ensure("/mnt/lts/a.mkv");
    }
}
