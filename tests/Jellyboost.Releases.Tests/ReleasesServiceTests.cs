using Jellyboost.Archive.Grab;
using Jellyboost.Grab;
using Jellyboost.Grab.Tests;
using Jellyboost.Releases;
using Xunit;

namespace Jellyboost.Releases.Tests;

public sealed class ReleasesServiceTests : IDisposable
{
    private const string Sts = "/library/movies/A/A.mkv";
    private const string Other = "/library/movies/B/B.mkv";

    private readonly FakeGrab _grab = new();
    private readonly FakeFiles _files = new();
    private readonly FixedConnection _conn = new();
    private readonly Guid _id = Guid.NewGuid();

    public void Dispose() => _grab.Dispose();

    private ReleasesService Service(ILocalTierSource? local = null, IReleasesPreparation? prep = null) => Make.Service(_grab, _files, _conn, local, prep);

    private static ReleasesFile File(string sts, bool archived = false, GrabSnapshot? snap = null) => new(Guid.NewGuid(), "A", sts, archived, snap);

    private static ReleasesItem Measured(int tier, int? effective = null, string kind = "movie", string title = "A")
        => new() { Kind = kind, Title = title, Tier = tier, EffectiveTier = effective ?? tier, Dub = new ReleasesDub { Status = "unknown" } };

    [Fact]
    public async Task Get_SummarisesTheTier_AndListsBetterOnes()
    {
        _files.Files = [File(Sts)];
        _grab.AddMovie(5, 603, "A", path: Sts, tier: 4);

        var view = (await Service().GetAsync(_id, default))!;

        Assert.Equal("live", view.Source);
        Assert.Equal([1, 2, 3], view.BetterTiers);
        Assert.True(view.Summary.CanImprove);
        Assert.Equal(4, view.Summary.WorstTier);
        Assert.Equal("standard", view.Ladder);
        Assert.Equal(new Dictionary<string, int> { ["4"] = 1 }, view.Summary.ByTier);
        Assert.Equal("movie", Assert.Single(view.Items).Kind);
    }

    [Fact]
    public async Task Get_SendsGrabsLadder_AsLanguageCodes()
    {
        _files.Files = [File(Sts)];
        _grab.AddMovie(5, 603, "A", path: Sts, tier: 2);
        _grab.Ladder = ("French", "english, french, Indonesian, klingon");

        var view = (await Service().GetAsync(_id, default))!;

        Assert.Equal(["fr"], view.DubLanguages);
        Assert.Equal(["en", "fr", "id"], view.SubLanguages);
        Assert.Equal("standard", view.Ladder);
        Assert.Null(view.LadderLanguage);
    }

    [Fact]
    public async Task Get_DefaultLadder_WhenGrabDoesNotSay_AndOnlyOneSettingsCallAMinute()
    {
        _files.Files = [File(Sts)];
        _grab.AddMovie(5, 603, "A", path: Sts, tier: 2);
        var service = Service();

        var view = (await service.GetAsync(_id, default))!;
        Assert.Equal(["fr"], view.DubLanguages);
        Assert.Equal(["en", "fr"], view.SubLanguages);

        _grab.Ladder = ("french", "english, french, indonesian");
        await service.GetAsync(_id, default);
        Assert.Single(_grab.Requests, r => r.Path == "/settings");
    }

    [Fact]
    public async Task Get_DubLadder_NamesTheDubLanguage()
    {
        _files.Files = [File(Sts)];
        _grab.AddMovie(5, 603, "A", path: Sts, tier: 2, language: "spanish");
        _grab.Ladder = ("french, spanish", "english");

        var view = (await Service().GetAsync(_id, default))!;

        Assert.Equal("es", view.Ladder);
        Assert.Equal("es", view.LadderLanguage);
        Assert.Equal(["fr", "es"], view.DubLanguages);
    }

    [Fact]
    public async Task Get_AnUpgradeAskedAndNotDownloading_IsASearchRunning_AndStopWithdrawsIt()
    {
        // "Find a better version": grab searches at its next tick, then may add subtitles; nothing downloads meanwhile
        _files.Files = [File(Sts)];
        var movie = _grab.AddMovie(5, 603, "A", path: Sts, tier: 2);
        FakeGrab.Ask(movie, -1, -1);

        var view = (await Service().GetAsync(_id, default))!;

        var walk = Assert.Single(view.Items).Walk!;
        Assert.Equal(("searching", true), (walk.Status, walk.Active));
        Assert.Equal(1, view.Summary.ActiveWalks);

        Assert.Equal(1, await Service().CancelAsync(_id, default));
        Assert.Single(_grab.Requests, r => r.Route == "DELETE /titles/5/upgrade");
        Assert.Null(Assert.Single((await Service().GetAsync(_id, default))!.Items).Walk);
    }

    [Fact]
    public async Task Get_OnlyTheEpisodeAsked_IsSearching_AndItsDonorShows()
    {
        // Carrie: only S01E02 asked; grab downloads a donor for its missing subtitles. S01E01 is not being worked on.
        var a = File("/media/series/S/S01E01.mkv");
        var b = File("/media/series/S/S01E02.mkv");
        _files.Files = [a, b];
        var show = _grab.AddSeries(3, 77, "S", 1, 2, pathOf: (_, e) => e == 1 ? a.StsPath : b.StsPath);
        FakeGrab.Ask(show, 1, 2);
        _grab.Downloads.Add(new GrabDownload { Id = 9, TitleId = 3, EpisodeIds = [3102], Purpose = "donor", State = "downloading", Progress = 45, Title = "S.S01E02.1080p.WEB-CAKES" });

        var items = (await Service().GetAsync(_id, default))!.Items.OrderBy(i => i.Title, StringComparer.Ordinal).ToList();

        Assert.Null(items[0].Walk);
        var walk = items[1].Walk!;
        Assert.Equal((-3, "downloading", 45.0), (walk.Id, walk.Status, walk.Progress));
        Assert.Contains("CAKES", walk.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_FrenchLadder_AndUnknownTier()
    {
        _files.Files = [File(Sts)];
        var movie = _grab.AddMovie(5, 603, "A", path: Sts, language: "french");
        _grab.Files[5][0].Tier = null;
        movie.Tier = null;

        var view = (await Service().GetAsync(_id, default))!;

        Assert.Equal("french", view.Ladder);
        Assert.Equal("fr", view.LadderLanguage);
        Assert.Equal(1, view.Summary.Unknown);
        Assert.Empty(view.BetterTiers);
        Assert.False(view.Summary.CanImprove);
    }

    [Fact]
    public async Task UnknownItem_IsNull_AndNotConfiguredThrowsBeforeAnyCall()
    {
        _files.Files = null;
        Assert.Null(await Service().GetAsync(_id, default));

        _files.Files = [File(Sts)];
        _conn.Connection = null;
        var e = await Assert.ThrowsAsync<GrabException>(() => Service().GetAsync(_id, default));
        Assert.Equal(GrabFailure.NotConfigured, e.Failure);
        Assert.Empty(_grab.Requests);
    }

    [Fact]
    public async Task ArchivedFile_SendsOnlyTheStsPath_AndFallsBackToTheSnapshotTier()
    {
        _files.Files = [File(Sts, true, Make.Snapshot(Sts, "movie", 5, 3))];

        var view = (await Service().GetAsync(_id, default))!;

        Assert.All(_grab.Requests.Where(r => r.Path == "/lookup"), r => Assert.Contains(Sts, r.Body));
        Assert.Equal("snapshot", view.Source);
        Assert.Equal(1, view.ArchivedCount);
        var t = Assert.Single(view.Items);
        Assert.True(t.FromSnapshot);
        Assert.Equal(3, t.EffectiveTier);
        Assert.Equal([1, 2], view.BetterTiers);
    }

    [Fact]
    public async Task LiveItemWins_OverTheSnapshotOfTheSameFile()
    {
        _files.Files = [File(Sts, true, Make.Snapshot(Sts, "movie", 500, 4))];
        _grab.AddMovie(5, 603, "A", path: Sts, tier: 2); // its file is 500, the one the snapshot remembers

        var view = (await Service().GetAsync(_id, default))!;

        var t = Assert.Single(view.Items);
        Assert.False(t.FromSnapshot);
        Assert.Equal(2, t.EffectiveTier);
    }

    [Fact]
    public async Task Search_StartsASearchForTheStsPath_AndReportsStartedAndRunning()
    {
        _files.Files = [File(Sts, true), File(Other)];
        _grab.AddMovie(5, 603, "A", path: Sts, tier: 4);
        _grab.AddMovie(6, 604, "B", path: Other, tier: 4);
        _grab.Downloads.Add(Make.Upgrade(8, 6));

        var (outcome, result) = (await Service().SearchAsync(_id, default))!.Value;

        Assert.Equal(ReleasesSearchOutcome.Started, outcome);
        Assert.Equal((1, 1), (result!.Started, result.AlreadyRunning));
        Assert.Equal(2, result.Item.Summary.ActiveWalks); // B downloading, A asked: searched at grab's next tick
        var ask = Assert.Single(_grab.Requests, r => r.Path.EndsWith("/upgrade", StringComparison.Ordinal));
        Assert.Equal("/titles/5/upgrade", ask.Path);
        Assert.DoesNotContain(_grab.Requests, r => r.Body.Contains("lts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Search_SaysWhenThereIsNothingBetter()
    {
        _files.Files = [File(Sts)];
        _grab.AddMovie(5, 603, "A", path: Sts, tier: 4);
        _grab.UpgradeItems = 0; // grab: nothing below tier 1 (the best that exists without a dub)

        var (_, result) = (await Service().SearchAsync(_id, default))!.Value;

        Assert.Equal((0, 0, 1), (result!.Started, result.AlreadyRunning, result.NothingBetter));
    }

    [Fact]
    public async Task Search_AtBestTier_DoesNotStartAnything()
    {
        _files.Files = [File(Sts)];
        _grab.AddMovie(5, 603, "A", path: Sts, tier: 1);

        var (outcome, _) = (await Service().SearchAsync(_id, default))!.Value;

        Assert.Equal(ReleasesSearchOutcome.AlreadyBest, outcome);
        Assert.DoesNotContain(_grab.Requests, r => r.Path.EndsWith("/search", StringComparison.Ordinal) || r.Path.EndsWith("/upgrade", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Search_NoFiles_AndUnknownFile()
    {
        _files.Files = [];
        Assert.Equal(ReleasesSearchOutcome.NoFiles, (await Service().SearchAsync(_id, default))!.Value.Outcome);

        // a file jellyboost-grab does not know, whose tier nobody measured, is searched and refused
        _files.Files = [File(Sts)];
        var e = await Assert.ThrowsAsync<GrabException>(() => Service().SearchAsync(_id, default));
        Assert.Equal(GrabFailure.NotFound, e.Failure);
    }

    [Fact]
    public async Task Cancel_CancelsEachActiveWalkOnce()
    {
        _files.Files = [File(Sts), File(Other)];
        _grab.AddMovie(5, 603, "A", path: Sts, tier: 4);
        _grab.AddMovie(6, 604, "B", path: Other, tier: 4);
        _grab.Downloads.Add(Make.Upgrade(7, 5));
        _grab.Downloads.Add(Make.Upgrade(8, 6));
        _grab.Downloads.Add(new GrabDownload { Id = 2, TitleId = 5, Purpose = "upgrade", State = "imported" });

        Assert.Equal(2, await Service().CancelAsync(_id, default));

        Assert.Equal(["DELETE /downloads/7", "DELETE /downloads/8"], _grab.Requests.Where(r => r.Method == "DELETE").Select(r => r.Route).Order());
        Assert.Equal(2, Assert.Single(_grab.Downloads).Id); // the finished one is left alone
    }

    // ---- tiers without jellyboost-grab

    [Fact]
    public async Task Get_FileJellyboostGrabDoesNotKnow_IsMeasuredLocally()
    {
        _files.Files = [File(Sts, true)];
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
        var snapshotted = File(Sts, true, Make.Snapshot(Sts, "movie", 5, 3));
        var other = File(Other, true);
        _files.Files = [snapshotted, other];
        var local = new FakeLocal { [Sts] = Measured(4), [other.StsPath] = Measured(5) };

        var view = (await Service(local).GetAsync(_id, default))!;

        Assert.Equal("snapshot", view.Source);
        Assert.Equal(new[] { true, false }, view.Items.Select(i => i.FromSnapshot).ToArray());
        Assert.Equal(new[] { false, true }, view.Items.Select(i => i.Measured).ToArray());
        Assert.Equal([other.StsPath], local.Asked); // the snapshot file is not measured
    }

    [Fact]
    public async Task Get_OnlyFilesJellyboostGrabDoesNotReport_AreMeasured()
    {
        var a = File("/media/series/S/S01E01.mkv");
        var b = File("/media/series/S/S01E02.mkv", true);
        _files.Files = [a, b];
        _grab.AddSeries(3, 77, "S", 1, 2, pathOf: (_, e) => e == 1 ? a.StsPath : null);
        var local = new FakeLocal { [a.StsPath] = Measured(1, kind: "series"), [b.StsPath] = Measured(4, kind: "series") };

        var view = (await Service(local).GetAsync(_id, default))!;

        Assert.Equal("live", view.Source);
        Assert.Equal(new[] { 2, 4 }, view.Items.Select(i => i.Tier!.Value).ToArray());
        Assert.Equal([b.StsPath], local.Asked);
    }

    [Fact]
    public async Task Get_WithoutLocalSource_AFileNobodyKnowsHasNoTier()
    {
        _files.Files = [File(Sts, true)];

        var view = (await Service().GetAsync(_id, default))!;

        Assert.Equal("none", view.Source);
        Assert.Empty(view.Items);
    }

    [Fact]
    public async Task Get_UnprobedFile_StaysUnknown()
    {
        _files.Files = [File(Sts)];

        var view = (await Service(new FakeLocal()).GetAsync(_id, default))!;

        Assert.Equal("none", view.Source);
    }

    // ---- search on files of the archive disk

    [Fact]
    public async Task Search_ArchivedFiles_AreRestoredFirst_AndNoSearchStartsYet()
    {
        _files.Files = [File(Sts, true), File(Other)];
        var prep = new FakePreparation();
        var local = new FakeLocal { [Sts] = Measured(4), [Other] = Measured(4) };
        var user = Guid.NewGuid();

        var (outcome, result) = (await Service(local, prep).SearchAsync(_id, default, user))!.Value;

        Assert.Equal(ReleasesSearchOutcome.Started, outcome);
        Assert.Equal((1, 0), (result!.Started, result.AlreadyRunning));
        Assert.Equal("restoring", result.Item.Preparing!.Phase);
        Assert.Equal((2, 1), (result.Item.Preparing.Files, result.Item.Preparing.FilesReady));
        Assert.Equal("measured", result.Item.Source);
        Assert.Equal([(_id, user)], prep.Begun);
        Assert.DoesNotContain(_grab.Requests, r => r.Path.EndsWith("/search", StringComparison.Ordinal) || r.Path.EndsWith("/upgrade", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Search_WhilePreparing_DoesNotBeginAgain_AndGetShowsThePhase()
    {
        _files.Files = [File(Sts, true)];
        var prep = new FakePreparation { Phase = "waiting-for-grab" };
        prep.Pending.Add(_id);

        var (_, result) = (await Service(new FakeLocal { [Sts] = Measured(4) }, prep).SearchAsync(_id, default))!.Value;
        var view = (await Service(new FakeLocal(), prep).GetAsync(_id, default))!;

        Assert.Equal((0, 1), (result!.Started, result.AlreadyRunning));
        Assert.Equal("waiting-for-grab", result.Item.Preparing!.Phase);
        Assert.Equal("waiting-for-grab", view.Preparing!.Phase);
        Assert.Empty(prep.Begun);
    }

    [Fact]
    public async Task Search_ArchivedAtBestTier_IsAlreadyBest_WithoutRestoring()
    {
        _files.Files = [File(Sts, true)];
        var prep = new FakePreparation();

        var (outcome, _) = (await Service(new FakeLocal { [Sts] = Measured(1) }, prep).SearchAsync(_id, default))!.Value;

        Assert.Equal(ReleasesSearchOutcome.AlreadyBest, outcome);
        Assert.Empty(prep.Begun);
    }

    [Fact]
    public async Task Search_NotArchived_GoesStraightToTheSearch_EvenWithPreparation()
    {
        _files.Files = [File(Sts)];
        _grab.AddMovie(5, 603, "A", path: Sts, tier: 4);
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
        var prep = new FakePreparation();
        prep.Pending.Add(_id);

        var cancelled = await Service(new FakeLocal(), prep).CancelAsync(_id, default);

        Assert.Equal(1, cancelled);
        Assert.Equal([_id], prep.Cancelled);
        Assert.Empty(prep.Pending);
    }

    [Fact]
    public void Coverage_IsByThePathJellyfinSees()
    {
        var files = new[] { File(Sts), File(Other), File("/library/movies/C/C.mkv/") };
        var live = new[] { new ReleasesItem { Path = Sts }, new ReleasesItem { Path = "/library/movies/C/C.mkv" }, new ReleasesItem() };

        Assert.Equal([true, false, true], ReleasesCoverage.Covered(files, live));
        Assert.Equal([false, false, false], ReleasesCoverage.Covered(files, []));
    }
}
