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

    // ---- tiers without arr-releases

    private ReleasesService Service(ILocalTierSource? local, IReleasesPreparation? prep = null) => new(Make.Client(_http, _conn), _files, _conn, local, prep);

    private static ReleasesItem Measured(int tier, int? effective = null, string app = "radarr", string title = "A")
        => new() { App = app, Title = title, Tier = tier, EffectiveTier = effective ?? tier, Dub = new ReleasesDub { Status = "unknown" } };

    [Fact]
    public async Task Get_FileArrReleasesDoesNotKnow_IsMeasuredLocally()
    {
        _files.Files = [File(Sts, true)];
        _http.Handler = (_, _) => (HttpStatusCode.OK, """{"items":[]}""");
        var local = new FakeLocal { [Sts] = Measured(4) };

        var view = (await Service(local).GetAsync(_id, default))!;

        Assert.Equal("measured", view.Source);
        Assert.Equal(4, view.Summary.WorstTier);
        Assert.Equal([1, 2, 3], view.BetterTiers);
        var t = Assert.Single(view.Items);
        Assert.True(t.Measured);
        Assert.False(t.FromSnapshot);
        Assert.Equal([Sts], local.Asked);
    }

    [Fact]
    public async Task Get_SnapshotBeatsMeasure_AndLiveBeatsBoth()
    {
        var snapshotted = File(Sts, true, Make.Snapshot(Sts, "radarr", 5, 3));
        var other = File("/library/movies/B/B.mkv", true);
        _files.Files = [snapshotted, other];
        _http.Handler = (_, _) => (HttpStatusCode.OK, """{"items":[]}""");
        var local = new FakeLocal { [Sts] = Measured(4), [other.StsPath] = Measured(5) };

        var view = (await Service(local).GetAsync(_id, default))!;

        Assert.Equal("snapshot", view.Source);
        Assert.Equal(new[] { true, false }, view.Items.Select(i => i.FromSnapshot).ToArray());
        Assert.Equal(new[] { false, true }, view.Items.Select(i => i.Measured).ToArray());
        Assert.Equal([other.StsPath], local.Asked); // the snapshot file is not measured
    }

    [Fact]
    public async Task Get_OnlyFilesWithoutALiveItemAreMeasured_ByPathOrByCount()
    {
        var a = File("/media/series/S/S01E01.mkv");
        var b = File("/media/series/S/S01E02.mkv", true);
        _files.Files = [a, b];
        var local = new FakeLocal { [a.StsPath] = Measured(1, app: "sonarr"), [b.StsPath] = Measured(4, app: "sonarr") };
        var mapper = new Jellyboost.Archive.Arr.ArrPathMapper(() => new Jellyboost.Archive.Arr.ArrPathMapOptions(), new Jellyboost.Archive.Arr.ArrLtsGuard(() => null));
        var service = new ReleasesService(Make.Client(_http, _conn), _files, _conn, local, null, mapper);

        // the live item names the file by the arr's path
        _http.Handler = (_, _) => (HttpStatusCode.OK, "{\"items\":[{\"app\":\"sonarr\",\"id\":9,\"path\":\"/tv/S/S01E01.mkv\",\"originalLanguage\":\"English\",\"tier\":2,\"effectiveTier\":2}]}");
        var byPath = (await service.GetAsync(_id, default))!;
        Assert.Equal("live", byPath.Source);
        Assert.Equal(new[] { 2, 4 }, byPath.Items.Select(i => i.Tier!.Value).ToArray());
        Assert.Equal([b.StsPath], local.Asked);

        // an item without a path stands for one unmatched file
        local.Asked.Clear();
        _http.Handler = (_, _) => (HttpStatusCode.OK, "{\"items\":[" + Make.Item("sonarr", 9, 2, 2) + "]}");
        var byCount = (await service.GetAsync(_id, default))!;
        Assert.Equal(2, byCount.Items.Length);
        Assert.Single(local.Asked);
    }

    [Fact]
    public async Task Get_WithoutLocalSource_AFileNobodyKnowsHasNoTier()
    {
        _files.Files = [File(Sts, true)];
        _http.Handler = (_, _) => (HttpStatusCode.OK, """{"items":[]}""");

        var view = (await Service().GetAsync(_id, default))!;

        Assert.Equal("none", view.Source);
        Assert.Empty(view.Items);
    }

    [Fact]
    public async Task Get_UnprobedFile_StaysUnknown()
    {
        _files.Files = [File(Sts)];
        _http.Handler = (_, _) => (HttpStatusCode.OK, """{"items":[]}""");

        var view = (await Service(new FakeLocal()).GetAsync(_id, default))!;

        Assert.Equal("none", view.Source);
    }

    // ---- search on files of the archive disk

    [Fact]
    public async Task Search_ArchivedFiles_AreRestoredFirst_AndNoWalkStartsYet()
    {
        _files.Files = [File(Sts, true), File("/library/movies/B/B.mkv")];
        _http.Handler = (_, _) => (HttpStatusCode.OK, """{"items":[]}""");
        var prep = new FakePreparation();
        var local = new FakeLocal { [Sts] = Measured(4), ["/library/movies/B/B.mkv"] = Measured(4) };
        var user = Guid.NewGuid();

        var (outcome, result) = (await Service(local, prep).SearchAsync(_id, default, user))!.Value;

        Assert.Equal(ReleasesSearchOutcome.Started, outcome);
        Assert.Equal((1, 0), (result!.Started, result.AlreadyRunning));
        Assert.Equal("restoring", result.Item.Preparing!.Phase);
        Assert.Equal((2, 1), (result.Item.Preparing.Files, result.Item.Preparing.FilesReady));
        Assert.Equal("measured", result.Item.Source);
        Assert.Equal([(_id, user)], prep.Begun);
        Assert.DoesNotContain(_http.Requests, r => r.Path == "/walks");
    }

    [Fact]
    public async Task Search_WhilePreparing_DoesNotBeginAgain_AndGetShowsThePhase()
    {
        _files.Files = [File(Sts, true)];
        _http.Handler = (_, _) => (HttpStatusCode.OK, """{"items":[]}""");
        var prep = new FakePreparation { Phase = "waiting-for-arr" };
        prep.Pending.Add(_id);

        var (_, result) = (await Service(new FakeLocal { [Sts] = Measured(4) }, prep).SearchAsync(_id, default))!.Value;
        var view = (await Service(new FakeLocal(), prep).GetAsync(_id, default))!;

        Assert.Equal((0, 1), (result!.Started, result.AlreadyRunning));
        Assert.Equal("waiting-for-arr", result.Item.Preparing!.Phase);
        Assert.Equal("waiting-for-arr", view.Preparing!.Phase);
        Assert.Empty(prep.Begun);
    }

    [Fact]
    public async Task Search_ArchivedAtBestTier_IsAlreadyBest_WithoutRestoring()
    {
        _files.Files = [File(Sts, true)];
        _http.Handler = (_, _) => (HttpStatusCode.OK, """{"items":[]}""");
        var prep = new FakePreparation();

        var (outcome, _) = (await Service(new FakeLocal { [Sts] = Measured(1) }, prep).SearchAsync(_id, default))!.Value;

        Assert.Equal(ReleasesSearchOutcome.AlreadyBest, outcome);
        Assert.Empty(prep.Begun);
    }

    [Fact]
    public async Task Search_NotArchived_GoesStraightToTheWalk_EvenWithPreparation()
    {
        _files.Files = [File(Sts)];
        _http.Handler = (route, _) => route switch
        {
            "POST /lookup" => (HttpStatusCode.OK, "{\"items\":[" + Make.Item("radarr", 5, 4, 4) + "]}"),
            "POST /walks" => (HttpStatusCode.Created, """{"walks":[{"id":7,"created":true}]}"""),
            _ => (HttpStatusCode.NotFound, "{}"),
        };
        var prep = new FakePreparation();

        var (outcome, result) = (await Service(new FakeLocal(), prep).SearchAsync(_id, default))!.Value;

        Assert.Equal(ReleasesSearchOutcome.Started, outcome);
        Assert.Equal(1, result!.Started);
        Assert.Null(result.Item.Preparing);
        Assert.Empty(prep.Begun);
    }

    [Fact]
    public async Task Cancel_DuringPreparation_CancelsThePendingSearch()
    {
        _files.Files = [File(Sts, true)];
        _http.Handler = (_, _) => (HttpStatusCode.OK, """{"items":[]}""");
        var prep = new FakePreparation();
        prep.Pending.Add(_id);

        var cancelled = await Service(new FakeLocal(), prep).CancelAsync(_id, default);

        Assert.Equal(1, cancelled);
        Assert.Equal([_id], prep.Cancelled);
        Assert.Empty(prep.Pending);
    }
}
