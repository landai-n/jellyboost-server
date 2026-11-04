using System.Net;
using Jellyboost.Releases;
using Xunit;

namespace Jellyboost.Releases.Tests;

public sealed class ReleasesServiceTests : IDisposable
{
    private const string Sts = "/library/movies/A/A.mkv";
    private readonly FakeReleasesHandler _http = new();

    public void Dispose() => _http.Dispose();

    private readonly FakeFiles _files = new();
    private readonly FixedConnection _conn = new();
    private readonly Guid _id = Guid.NewGuid();

    private ReleasesService Service() => new(Make.Client(_http, _conn), _files, _conn);

    private static ReleasesFile File(string sts, bool archived = false, Jellyboost.Archive.Arr.ArrSnapshot? snap = null) => new(Guid.NewGuid(), "A", sts, archived, snap);

    [Fact]
    public async Task Get_SummarisesTheTier_AndListsBetterOnes()
    {
        _files.Files = [File(Sts)];
        _http.Handler = (_, _) => (HttpStatusCode.OK, "{\"items\":[" + Make.Item("radarr", 5, 4, 4) + "]}");

        var view = (await Service().GetAsync(_id, default))!;

        Assert.Equal("live", view.Source);
        Assert.Equal([1, 2, 3], view.BetterTiers);
        Assert.True(view.Summary.CanImprove);
        Assert.Equal(4, view.Summary.WorstTier);
        Assert.Equal("standard", view.Ladder);
        Assert.Equal(new Dictionary<string, int> { ["4"] = 1 }, view.Summary.ByTier);
    }

    [Fact]
    public async Task Get_FrenchLadder_AndUnknownTier()
    {
        _files.Files = [File(Sts)];
        _http.Handler = (_, _) => (HttpStatusCode.OK, "{\"items\":[" + Make.Item("radarr", 5, null, null, lang: "French") + "]}");

        var view = (await Service().GetAsync(_id, default))!;

        Assert.Equal("french", view.Ladder);
        Assert.Equal(1, view.Summary.Unknown);
        Assert.Empty(view.BetterTiers);
        Assert.False(view.Summary.CanImprove);
    }

    [Fact]
    public async Task UnknownItem_IsNull_AndNotConfiguredThrowsBeforeAnyCall()
    {
        _files.Files = null;
        Assert.Null(await Service().GetAsync(_id, default));

        _conn.Connection = null;
        var e = await Assert.ThrowsAsync<ReleasesException>(() => Service().GetAsync(_id, default));
        Assert.Equal(ReleasesFailure.NotConfigured, e.Failure);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task ArchivedFile_SendsOnlyTheStsPath_AndFallsBackToTheSnapshotTier()
    {
        _files.Files = [File(Sts, true, Make.Snapshot(Sts, "radarr", 5, 3))];
        _http.Handler = (_, _) => (HttpStatusCode.OK, """{"items":[]}""");

        var view = (await Service().GetAsync(_id, default))!;

        Assert.All(_http.Requests, r => Assert.Contains(Sts, r.Body));
        Assert.Equal("snapshot", view.Source);
        Assert.Equal(1, view.ArchivedCount);
        var t = Assert.Single(view.Items);
        Assert.True(t.FromSnapshot);
        Assert.Equal(3, t.EffectiveTier);
        Assert.Equal([1, 2], view.BetterTiers);
    }

    [Fact]
    public async Task LiveItemWins_OverTheSnapshotOfTheSameItem()
    {
        _files.Files = [File(Sts, true, Make.Snapshot(Sts, "radarr", 5, 4))];
        _http.Handler = (_, _) => (HttpStatusCode.OK, "{\"items\":[" + Make.Item("radarr", 5, 2, 2) + "]}");

        var view = (await Service().GetAsync(_id, default))!;

        var t = Assert.Single(view.Items);
        Assert.False(t.FromSnapshot);
        Assert.Equal(2, t.EffectiveTier);
    }

    [Fact]
    public async Task Search_StartsWalksForStsPaths_AndReportsNewAndRunning()
    {
        _files.Files = [File(Sts, true)];
        var polled = 0;
        _http.Handler = (route, _) => route switch
        {
            "POST /lookup" => (HttpStatusCode.OK, "{\"items\":[" + Make.Item("radarr", 5, 4, 4, polled++ > 0 ? Make.Walk(7, "queued") : null) + "]}"),
            "POST /walks" => (HttpStatusCode.Created, """{"walks":[{"id":7,"created":true},{"id":8,"created":false}]}"""),
            _ => (HttpStatusCode.NotFound, "{}"),
        };

        var (outcome, result) = (await Service().SearchAsync(_id, default))!.Value;

        Assert.Equal(ReleasesSearchOutcome.Started, outcome);
        Assert.Equal((1, 1), (result!.Started, result.AlreadyRunning));
        Assert.Equal(1, result.Item.Summary.ActiveWalks);
        Assert.All(_http.Requests.Where(r => r.Path == "/walks"), r => Assert.Contains(Sts, r.Body));
    }

    [Fact]
    public async Task Search_AtBestTier_DoesNotStartAnything()
    {
        _files.Files = [File(Sts)];
        _http.Handler = (_, _) => (HttpStatusCode.OK, "{\"items\":[" + Make.Item("radarr", 5, 1, 1) + "]}");

        var (outcome, _) = (await Service().SearchAsync(_id, default))!.Value;

        Assert.Equal(ReleasesSearchOutcome.AlreadyBest, outcome);
        Assert.DoesNotContain(_http.Requests, r => r.Path == "/walks");
    }

    [Fact]
    public async Task Search_NoFiles_AndUnknownArchivedFile()
    {
        _files.Files = [];
        Assert.Equal(ReleasesSearchOutcome.NoFiles, (await Service().SearchAsync(_id, default))!.Value.Outcome);

        _files.Files = [File(Sts, true)];
        _http.Handler = (route, _) => route == "POST /lookup" ? (HttpStatusCode.OK, """{"items":[]}""") : (HttpStatusCode.NotFound, """{"error":"no Radarr / Sonarr file at these paths"}""");
        var e = await Assert.ThrowsAsync<ReleasesException>(() => Service().SearchAsync(_id, default));
        Assert.Equal(ReleasesFailure.NotFound, e.Failure);
        Assert.Contains("Restore", e.Message);
    }

    [Fact]
    public async Task Cancel_CancelsEachActiveWalkOnce()
    {
        _files.Files = [File(Sts), File("/library/movies/B/B.mkv")];
        _http.Handler = (route, _) => route switch
        {
            "POST /lookup" => (HttpStatusCode.OK, "{\"items\":[" + Make.Item("sonarr", 1, 4, 4, Make.Walk(7, "downloading")) + "," + Make.Item("sonarr", 2, 4, 4, Make.Walk(7, "downloading")) + "," + Make.Item("sonarr", 3, 4, 4, Make.Walk(2, "done")) + "]}"),
            "DELETE /walks/7" => (HttpStatusCode.OK, "{}"),
            _ => (HttpStatusCode.NotFound, "{}"),
        };

        Assert.Equal(1, await Service().CancelAsync(_id, default));
        Assert.Single(_http.Requests, r => r.Method == HttpMethod.Delete);
    }
}
