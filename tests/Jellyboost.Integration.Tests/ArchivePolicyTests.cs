using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Serialization;
using Jellyboost.Abstractions;
using Jellyboost.Archive;
using Jellyboost.Archive.Configuration;
using Jellyboost.Data.Entities;
using Jellyboost.Discover;
using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Storage;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>The archive server with a scriptable watchlist source standing in for Discover.</summary>
public sealed class PolicyFactory : ArchiveFactory
{
    public FakeWatchlist Watchlist { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => services.AddSingleton<IArchiveWatchlistSource>(Watchlist));
    }
}

public sealed class FakeWatchlist : IArchiveWatchlistSource
{
    public List<ArchiveWatchlistEntry> Entries { get; } = new();

    public IReadOnlyList<ArchiveWatchlistEntry> GetWatchlist() => Entries.ToArray();
}

/// <summary>
/// Phase 3: the automatic archiving policy. Every test builds its own library, ages its own items and puts them back to "added
/// now" afterwards, so the candidate list of one test never leaks into the next.
/// </summary>
[Collection("Archive")]
public sealed class ArchivePolicyTests : ArchiveTestBase, IClassFixture<PolicyFactory>, IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private readonly PolicyFactory _pf;
    private readonly List<Guid> _aged = new();
    private readonly DateTime _started = DateTime.UtcNow;

    public ArchivePolicyTests(PolicyFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
        _pf = factory;
    }

    private ArchivePolicy Policy => _f.Services.GetRequiredService<ArchivePolicy>();

    private ArchiveJobStore Store => _f.Services.GetRequiredService<ArchiveJobStore>();

    private ArchiveMover Mover => _f.Services.GetRequiredService<ArchiveMover>();

    private ArchiveWorker Worker => _f.Services.GetRequiredService<ArchiveWorker>();

    private ArchiveRequestPlanner Planner => _f.Services.GetRequiredService<ArchiveRequestPlanner>();

    private IUserManager Users => _f.Services.GetRequiredService<IUserManager>();

    private PlayedMarkService Marks => _f.Services.GetRequiredService<PlayedMarkService>();

    private IUserDataManager UserData => _f.Services.GetRequiredService<IUserDataManager>();

    private User Admin => Users.GetUsers().First(u => u.HasPermission(PermissionKind.IsAdministrator));

    public async Task InitializeAsync()
    {
        await ClientAsync();
        await Worker.Recovered;
        await Store.CancelWhereAsync(_ => true, "test cleanup");
        await WaitUntilAsync(() => Mover.CurrentJobId.Equals(Guid.Empty), "the mover to be idle");
        SetPolicy(_ => { });
    }

    public async Task DisposeAsync()
    {
        await Store.CancelWhereAsync(_ => true, "test cleanup");
        await WaitUntilAsync(() => Mover.CurrentJobId.Equals(Guid.Empty), "the mover to be idle");
        foreach (var id in _aged)
        {
            if (Library.GetItemById(id) is { } item)
            {
                item.DateCreated = DateTime.UtcNow;
                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
            }
        }

        _pf.Watchlist.Entries.Clear();
        _f.Disk.FreeBytes = null;
        _f.Disk.Prefix = null;
        var config = _f.Services.GetRequiredService<IServerConfigurationManager>();
        config.SaveConfiguration(JellyboostArchiveConfiguration.Key, new JellyboostArchiveConfiguration());
    }

    // ---------------------------------------------------------------- thresholds

    [Fact]
    public async Task Thresholds_AddedLongAgoAndNotPlayedRecently()
    {
        var movies = await MakeMoviesAsync("pol-mv-thresholds", ["Never Played (2001)", "Idle (2002)", "Played Lately (2003)", "Brand New (2004)"]);
        await AgeAsync(movies[0], 200);
        await AgeAsync(movies[1], 200);
        await AgeAsync(movies[2], 200);
        await AgeAsync(movies[3], 10);
        PlayedAt(Admin, movies[1], DateTime.UtcNow.AddDays(-100));
        PlayedAt(Admin, movies[2], DateTime.UtcNow.AddDays(-10));
        PlayedAt(Admin, movies[3], DateTime.UtcNow.AddDays(-100));

        var e = await Policy.PreviewAsync(CancellationToken.None);

        var never = Candidate(e, movies[0]);
        Assert.Equal("never-played", never.Reason);
        Assert.Null(never.LastPlayedAt);
        Assert.True(never.Bytes > 0, "the size comes from the library, not from the disk");
        Assert.Equal("movie", never.Kind);
        var idle = Candidate(e, movies[1]);
        Assert.Equal("idle", idle.Reason);
        Assert.Equal("100", idle.Detail);
        Assert.Equal("recently-played", Excluded(e, movies[2]).Reason);
        Assert.Equal("too-new", Excluded(e, movies[3]).Reason);

        // the limits are the settings'
        var strict = await Policy.EvaluateAsync(new ArchivePolicySettings(true, 300, 60, "all", 20), DateTime.UtcNow, CancellationToken.None);
        Assert.Equal("too-new", Excluded(strict, movies[0]).Reason);
        var lenient = await Policy.EvaluateAsync(new ArchivePolicySettings(true, 90, 5, "all", 20), DateTime.UtcNow, CancellationToken.None);
        Assert.Equal("idle", Candidate(lenient, movies[2]).Reason);
        var edge = await Policy.EvaluateAsync(new ArchivePolicySettings(true, 90, 60, "all", 20), DateTime.UtcNow, CancellationToken.None);
        Assert.Contains(edge.Candidates, c => c.ItemId.Equals(movies[1].Item.Id));
        Assert.Equal("too-new", Excluded(edge, movies[3]).Reason); // played long ago but added 10 days ago
    }

    [Fact]
    public async Task LatestPlayByAnyoneCounts()
    {
        var movies = await MakeMoviesAsync("pol-mv-anyone", ["Shared (2001)", "Only Old (2002)"]);
        await AgeAsync(movies[0], 200);
        await AgeAsync(movies[1], 200);
        var other = await Users.CreateUserAsync("viewer" + Guid.NewGuid().ToString("N")[..6]);
        PlayedAt(Admin, movies[0], DateTime.UtcNow.AddDays(-100));
        PlayedAt(other, movies[0], DateTime.UtcNow.AddDays(-5));
        PlayedAt(Admin, movies[1], DateTime.UtcNow.AddDays(-100));
        PlayedAt(other, movies[1], DateTime.UtcNow.AddDays(-90));

        var e = await Policy.PreviewAsync(CancellationToken.None);

        var shared = Excluded(e, movies[0]);
        Assert.Equal("recently-played", shared.Reason);
        Assert.Equal("5", shared.Detail);
        Assert.Equal("idle", Candidate(e, movies[1]).Reason);
        Assert.Equal("90", Candidate(e, movies[1]).Detail);
    }

    // ---------------------------------------------------------------- watchlist

    [Fact]
    public async Task Favorites_ProtectTheItem_TheSeason_OrTheWholeSeries()
    {
        var movies = await MakeMoviesAsync("pol-mv-fav", ["Loved (2001)", "Ignored (2002)"]);
        var shows = await MakeSeriesAsync("pol-tv-fav", [("Series Fav", [2, 2]), ("Season Fav", [2, 2]), ("Episode Fav", [2, 2]), ("No Fav", [2, 2])]);
        foreach (var m in movies)
        {
            await AgeAsync(m, 200);
        }

        foreach (var e in shows.SelectMany(s => s.Episodes))
        {
            await AgeAsync(e, 200);
        }

        Favorite(movies[0].Item);
        Favorite(Library.GetItemById(shows[0].SeriesId)!);
        Favorite(Library.GetItemById(shows[1].Seasons[0])!);
        Favorite(shows[2].Episodes[0]);

        var ev = await Policy.PreviewAsync(CancellationToken.None);

        Assert.Equal("favorite", Excluded(ev, movies[0].Item.Id).Reason);
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(movies[1].Item.Id));
        Assert.Equal("favorite-series", Excluded(ev, shows[0].Seasons[0]).Reason);
        Assert.Equal("favorite-series", Excluded(ev, shows[0].Seasons[1]).Reason); // a series favorite protects every season
        Assert.Equal("favorite-season", Excluded(ev, shows[1].Seasons[0]).Reason);
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(shows[1].Seasons[1])); // a season favorite protects only that season
        Assert.Equal("favorite", Excluded(ev, shows[2].Seasons[0]).Reason); // a favorite episode keeps its season whole
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(shows[2].Seasons[1]));
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(shows[3].Seasons[0]));
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(shows[3].Seasons[1]));
    }

    [Fact]
    public async Task InProgressAndNextUp_ProtectTheSeasonBeingWatched_UntilItIsAbandoned()
    {
        var shows = await MakeSeriesAsync("pol-tv-watching", [("Mid Episode", [3, 2]), ("Between Seasons", [2, 2]), ("Finished", [2, 2]), ("Untouched", [2, 2]), ("Abandoned Mid", [2, 2]), ("Abandoned Between", [2, 2])]);
        foreach (var e in shows.SelectMany(s => s.Episodes))
        {
            await AgeAsync(e, 200);
        }

        var admin = Admin;
        var longAgo = DateTime.UtcNow.AddDays(-150);
        var lately = DateTime.UtcNow.AddDays(-10);

        // finished season 1 long ago, stopped halfway through an episode of season 2 lately
        foreach (var e in shows[0].Episodes.Where(e => e.ParentIndexNumber == 1))
        {
            Save(admin, e, d => MarkPlayed(d, longAgo));
        }

        Save(admin, shows[0].Episodes.Single(e => e.ParentIndexNumber == 2 && e.IndexNumber == 1), d => MarkPaused(d, lately));

        // finished season 1 lately, nothing of season 2: Next Up is season 2 episode 1
        foreach (var e in shows[1].Episodes.Where(e => e.ParentIndexNumber == 1))
        {
            Save(admin, e, d => MarkPlayed(d, lately));
        }

        // watched everything
        foreach (var e in shows[2].Episodes)
        {
            Save(admin, e, d => MarkPlayed(d, longAgo));
        }

        // the same two situations, but nobody came back for 150 days: abandoned, they no longer protect
        foreach (var e in shows[4].Episodes.Where(e => e.ParentIndexNumber == 1))
        {
            Save(admin, e, d => MarkPlayed(d, longAgo));
        }

        Save(admin, shows[4].Episodes.Single(e => e.ParentIndexNumber == 2 && e.IndexNumber == 1), d => MarkPaused(d, longAgo));
        foreach (var e in shows[5].Episodes.Where(e => e.ParentIndexNumber == 1))
        {
            Save(admin, e, d => MarkPlayed(d, longAgo));
        }

        var ev = await Policy.PreviewAsync(CancellationToken.None);

        Assert.Equal("in-progress", Excluded(ev, shows[0].Seasons[1]).Reason);
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(shows[0].Seasons[0]));
        Assert.Equal("next-up", Excluded(ev, shows[1].Seasons[1]).Reason);
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(shows[2].Seasons[0]) && c.Reason == "idle");
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(shows[2].Seasons[1]) && c.Reason == "idle");
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(shows[3].Seasons[1]) && c.Reason == "never-played");
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(shows[4].Seasons[1]));
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(shows[5].Seasons[1]));
    }

    [Fact]
    public async Task InProgress_OfADisabledUser_DoesNotProtect()
    {
        var movies = await MakeMoviesAsync("pol-mv-disabled", ["Paused By Ghost (2001)", "Paused By Admin (2002)"]);
        await AgeAsync(movies[0], 200);
        await AgeAsync(movies[1], 200);
        var ghost = await Users.CreateUserAsync("ghost" + Guid.NewGuid().ToString("N")[..6]);
        ghost.SetPermission(PermissionKind.IsDisabled, true);
        await Users.UpdateUserAsync(ghost);
        Save(ghost, movies[0].Item, d => MarkPaused(d, DateTime.UtcNow.AddDays(-150)));
        Save(Admin, movies[1].Item, d => MarkPaused(d, DateTime.UtcNow.AddDays(-10)));

        var ev = await Policy.PreviewAsync(CancellationToken.None);

        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(movies[0].Item.Id));
        Assert.Equal("in-progress", Excluded(ev, movies[1].Item.Id).Reason);
    }

    [Fact]
    public async Task DiscoverRequests_ProtectTitlesThroughTheOptionalWatchlistSource()
    {
        var movies = await MakeMoviesAsync("pol-mv-request", ["Requested (2001)", "Not Requested (2002)"]);
        var shows = await MakeSeriesAsync("pol-tv-request", [("Requested Show", [2, 2]), ("Requested Season", [2, 2])]);
        foreach (var m in movies)
        {
            await AgeAsync(m, 200);
        }

        foreach (var e in shows.SelectMany(s => s.Episodes))
        {
            await AgeAsync(e, 200);
        }

        _pf.Watchlist.Entries.Add(new ArchiveWatchlistEntry(movies[0].Item.Id, "request", "alice"));
        _pf.Watchlist.Entries.Add(new ArchiveWatchlistEntry(shows[0].SeriesId, "request", "bob"));
        _pf.Watchlist.Entries.Add(new ArchiveWatchlistEntry(shows[1].Seasons[1], "request", "carol"));

        var ev = await Policy.PreviewAsync(CancellationToken.None);

        var requested = Excluded(ev, movies[0].Item.Id);
        Assert.Equal("request", requested.Reason);
        Assert.Equal("alice", requested.Detail);
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(movies[1].Item.Id));
        Assert.Equal("request", Excluded(ev, shows[0].Seasons[0]).Reason);
        Assert.Equal("request", Excluded(ev, shows[0].Seasons[1]).Reason);
        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(shows[1].Seasons[0]));
        Assert.Equal("request", Excluded(ev, shows[1].Seasons[1]).Reason);

        // without the source (Discover not registered) the titles are plain candidates again
        _pf.Watchlist.Entries.Clear();
        Assert.Contains((await Policy.PreviewAsync(CancellationToken.None)).Candidates, c => c.ItemId.Equals(movies[0].Item.Id));
    }

    [Fact]
    public async Task DiscoverWatchlist_ListsLibraryTitlesTheRequesterHasNotWatched()
    {
        var movies = await MakeMoviesAsync("pol-mv-discover", ["Wanted (2001)", "Watched (2002)", "Foreign (2003)"]);
        var shows = await MakeSeriesAsync("pol-tv-discover", [("Wanted Show", [2, 2])]);
        movies[0].Item.SetProviderId(MetadataProvider.Tmdb, "910001");
        movies[1].Item.SetProviderId(MetadataProvider.Tmdb, "910002");
        movies[2].Item.SetProviderId(MetadataProvider.Tmdb, "910003");
        foreach (var m in movies)
        {
            await m.Item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        }

        var series = Library.GetItemById(shows[0].SeriesId)!;
        series.SetProviderId(MetadataProvider.Tmdb, "910004");
        await series.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        Save(Admin, movies[1].Item, d => MarkPlayed(d, DateTime.UtcNow));

        var store = _f.Services.GetRequiredService<StateStore>();
        var previous = store.LoadRequests();
        try
        {
            var at = DateTime.UtcNow;
            var who = Admin.Id.ToString("N");
            store.SaveRequests(new Dictionary<string, RequestRecord>
            {
                ["movie:910001"] = new() { UserId = who, UserName = "admin", At = at },
                ["movie:910002"] = new() { UserId = who, UserName = "admin", At = at },
                ["movie:910003"] = new() { UserId = Guid.NewGuid().ToString("N"), UserName = "nobody", At = at },
                ["tv:910004"] = new() { UserId = who, UserName = "admin", At = at, Seasons = [2] },
            });
            _f.Services.GetRequiredService<LibraryIndex>().Invalidate();

            var entries = _f.Services.GetServices<IArchiveWatchlistSource>().OfType<DiscoverArchiveWatchlist>().Single().GetWatchlist();

            Assert.Contains(entries, e => e.ItemId.Equals(movies[0].Item.Id) && e.Reason == "request" && e.Detail == "admin");
            Assert.DoesNotContain(entries, e => e.ItemId.Equals(movies[1].Item.Id)); // already watched by the requester
            Assert.DoesNotContain(entries, e => e.ItemId.Equals(movies[2].Item.Id)); // requester is gone
            Assert.Equal(shows[0].Seasons[1], Assert.Single(entries, e => shows[0].Seasons.Contains(e.ItemId)).ItemId); // only the requested season
        }
        finally
        {
            store.SaveRequests(previous);
            _f.Services.GetRequiredService<LibraryIndex>().Invalidate();
        }
    }

    // ---------------------------------------------------------------- seasons

    [Fact]
    public async Task Seasons_AreEvaluatedOneByOne_AgeByNewestEpisode_PlaysBySeason()
    {
        var shows = await MakeSeriesAsync("pol-tv-seasons", [("Many Seasons", [2, 3, 2, 2])]);
        var s = shows[0];
        foreach (var e in s.Episodes)
        {
            await AgeAsync(e, 200);
        }

        // season 2 got a new episode ten days ago
        await AgeAsync(s.Episodes.Single(e => e.ParentIndexNumber == 2 && e.IndexNumber == 3), 10);

        // season 1 was watched ten days ago; season 3 a hundred days ago (by someone no Next Up is kept for)
        var viewer = await Users.CreateUserAsync("former" + Guid.NewGuid().ToString("N")[..6]);
        viewer.SetPermission(PermissionKind.IsDisabled, true);
        await Users.UpdateUserAsync(viewer);
        PlayedAt(viewer, s.Episodes.First(e => e.ParentIndexNumber == 1), DateTime.UtcNow.AddDays(-10));
        PlayedAt(viewer, s.Episodes.First(e => e.ParentIndexNumber == 3), DateTime.UtcNow.AddDays(-100));

        var ev = await Policy.PreviewAsync(CancellationToken.None);

        Assert.Equal("recently-played", Excluded(ev, s.Seasons[0]).Reason);
        Assert.Equal("too-new", Excluded(ev, s.Seasons[1]).Reason);
        var three = Assert.Single(ev.Candidates, c => c.ItemId.Equals(s.Seasons[2]));
        Assert.Equal("idle", three.Reason);
        Assert.Equal("season", three.Kind);
        Assert.Equal(s.SeriesId, three.SeriesId);
        Assert.Equal(2, three.Files.Count);
        Assert.Equal(s.Episodes.Where(e => e.ParentIndexNumber == 3).Sum(e => new FileInfo(e.Path).Length), three.Bytes);
        Assert.Equal("never-played", Assert.Single(ev.Candidates, c => c.ItemId.Equals(s.Seasons[3])).Reason);
    }

    // ---------------------------------------------------------------- hysteresis, free space, state

    [Fact]
    public async Task RestoredItem_IsNotArchivedAgainUntilItWasIdleForTheFullPeriod()
    {
        var movies = await MakeMoviesAsync("pol-mv-restored", ["Come Back (2001)"]);
        var movie = movies[0];
        await AgeAsync(movie, 200);
        await Planner.EnqueueAsync(movie.Item, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None);
        await WaitUntilAsync(() => Inventory.GetByItem(movie.Item.Id) is { Tier: StorageTier.Lts }, "the archive");
        Assert.DoesNotContain((await Policy.PreviewAsync(CancellationToken.None)).Candidates, c => c.ItemId.Equals(movie.Item.Id));

        await Planner.EnqueueAsync(movie.Item, ArchiveJob.KindRestore, ArchiveJob.OriginManual, null, null, CancellationToken.None);
        await WaitUntilAsync(() => Inventory.GetByItem(movie.Item.Id) is { Tier: StorageTier.Sts }, "the restore");

        var just = Excluded(await Policy.PreviewAsync(CancellationToken.None), movie.Item.Id);
        Assert.Equal("recently-accessed", just.Reason);

        // it was last read 59 days ago: still too soon; 61 days ago: fair game
        var fileId = Inventory.GetByItem(movie.Item.Id)!.FileId;
        await Inventory.MutateAsync(fileId, r => TouchRow(r, -59), CancellationToken.None);
        Assert.Equal("recently-accessed", Excluded(await Policy.PreviewAsync(CancellationToken.None), movie.Item.Id).Reason);
        await Inventory.MutateAsync(fileId, r => TouchRow(r, -61), CancellationToken.None);
        Assert.Contains((await Policy.PreviewAsync(CancellationToken.None)).Candidates, c => c.ItemId.Equals(movie.Item.Id));
    }

    [Fact]
    public async Task UntilFreeMode_ArchivesTheOldestFirst_AndStopsOnceEnoughIsFree()
    {
        var movies = await MakeMoviesAsync("pol-mv-untilfree", [("Oldest (2001)", 400_000), ("Middle (2002)", 300_000), ("Newest (2003)", 200_000), ("Too New (2004)", 100_000)]);
        await AgeAsync(movies[0], 400);
        await AgeAsync(movies[1], 300);
        await AgeAsync(movies[2], 200);
        await AgeAsync(movies[3], 5);
        var settings = new ArchivePolicySettings(true, 90, 60, ArchivePolicySettings.ModeUntilFree, 50);
        var total = _f.Disk.GetTotalBytes(_f.Sts);
        var target = total / 100 * 50;
        _f.Disk.Prefix = _f.Sts;

        // 0.4 MB short: the oldest alone is enough
        _f.Disk.FreeBytes = target - 150_000;
        var one = await Policy.EvaluateAsync(settings, DateTime.UtcNow, CancellationToken.None);
        Assert.Equal(new[] { movies[0].Item.Id }, one.Candidates.Select(c => c.ItemId));
        Assert.Equal("free-space-ok", Excluded(one, movies[1].Item.Id).Reason);
        Assert.Equal("free-space-ok", Excluded(one, movies[2].Item.Id).Reason);
        Assert.Equal("too-new", Excluded(one, movies[3].Item.Id).Reason);

        // the oldest frees 400 kB, the middle one 300 kB: 650 kB short needs both, and in that order
        _f.Disk.FreeBytes = target - 650_000;
        var two = await Policy.EvaluateAsync(settings, DateTime.UtcNow, CancellationToken.None);
        Assert.Equal(new[] { movies[0].Item.Id, movies[1].Item.Id }, two.Candidates.Select(c => c.ItemId));

        // far short: everything eligible, still oldest first
        _f.Disk.FreeBytes = 0;
        var all = await Policy.EvaluateAsync(settings, DateTime.UtcNow, CancellationToken.None);
        Assert.Equal(new[] { movies[0].Item.Id, movies[1].Item.Id, movies[2].Item.Id }, all.Candidates.Select(c => c.ItemId).Where(i => movies.Any(m => m.Item.Id.Equals(i))));

        // enough free already: nothing
        _f.Disk.FreeBytes = target + 1;
        var none = await Policy.EvaluateAsync(settings, DateTime.UtcNow, CancellationToken.None);
        Assert.DoesNotContain(none.Candidates, c => movies.Any(m => m.Item.Id.Equals(c.ItemId)));
        Assert.Equal("free-space-ok", Excluded(none, movies[0].Item.Id).Reason);

        // and the "all" mode ignores free space
        var archiveAll = await Policy.EvaluateAsync(settings with { Mode = ArchivePolicySettings.ModeAll }, DateTime.UtcNow, CancellationToken.None);
        Assert.Equal(3, archiveAll.Candidates.Count(c => movies.Any(m => m.Item.Id.Equals(c.ItemId))));
    }

    [Fact]
    public async Task LtsBudget_QueuesOnlyWhatFits_OldestFirst_AndListsTheRestAsLtsFull_WithoutTouchingLts()
    {
        var movies = await MakeMoviesAsync("pol-mv-ltsbudget", [("Old Big (2001)", 400_000), ("Mid (2002)", 300_000), ("Young (2003)", 200_000)]);
        await AgeAsync(movies[0], 400);
        await AgeAsync(movies[1], 300);
        await AgeAsync(movies[2], 200);
        _f.Disk.Prefix = _f.Lts;
        _f.Log.Reset();

        // room for the oldest and the youngest only (the middle one no longer fits after the oldest; the smaller one still does)
        _f.Disk.FreeBytes = 650_000;
        var e = await Policy.PreviewAsync(CancellationToken.None);
        Assert.Equal(new[] { movies[0].Item.Id, movies[2].Item.Id }, e.Candidates.Select(c => c.ItemId).Where(i => movies.Any(m => m.Item.Id.Equals(i))));
        var full = Excluded(e, movies[1]);
        Assert.Equal("lts-full", full.Reason);
        Assert.Equal($"{full.Bytes}/250000", full.Detail);

        Assert.True(_f.Log.LtsHits.Count == 0, "LTS hits while selecting:\n" + string.Join("\n", _f.Log.LtsHits.Distinct()));

        // a run queues the same, and nothing else
        SetPolicy(c => c.PolicyEnabled = true);
        _f.Disk.FreeBytes = 450_000;
        using var hold = new HoldMover(Mover);
        var run = await Policy.RunAsync(CancellationToken.None);
        Assert.Equal(new[] { movies[0].Item.Id }, run.Evaluation.Candidates.Select(c => c.ItemId).Where(i => movies.Any(m => m.Item.Id.Equals(i))));
        Assert.Equal(1, run.JobsQueued);
    }

    [Fact]
    public async Task LtsBudget_CountsJobsAlreadyQueued_AndUnknownFreeSpaceQueuesNothing()
    {
        var movies = await MakeMoviesAsync("pol-mv-ltsunknown", [("First (2001)", 300_000), ("Second (2002)", 300_000)]);
        await AgeAsync(movies[0], 400);
        await AgeAsync(movies[1], 300);
        _f.Disk.Prefix = _f.Lts;

        // a manual job for the first movie (held back by a mover that cannot start) uses up the room
        _f.Disk.FreeBytes = 400_000;
        using (new HoldMover(Mover))
        {
            await Planner.EnqueueAsync(movies[0].Item, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None);
            var e = await Policy.PreviewAsync(CancellationToken.None);
            Assert.Equal("job-active", Excluded(e, movies[0]).Reason);
            Assert.Equal("lts-full", Excluded(e, movies[1]).Reason);
            await Store.CancelWhereAsync(_ => true, "test cleanup");
        }

        _f.Disk.FreeBytes = long.MaxValue; // the volume cannot be read
        var unknown = await Policy.PreviewAsync(CancellationToken.None);
        Assert.DoesNotContain(unknown.Candidates, c => movies.Any(m => m.Item.Id.Equals(c.ItemId)));
        Assert.Equal("lts-space-unknown", Excluded(unknown, movies[1]).Reason);
    }

    [Fact]
    public async Task Run_IsOffByDefault_ThenQueuesExactlyThePreview_AtPolicyOrigin_WithoutDuplicates()
    {
        var movies = await MakeMoviesAsync("pol-mv-run", ["Run One (2001)", "Run Two (2002)", "Run Fresh (2003)"]);
        await AgeAsync(movies[0], 200);
        await AgeAsync(movies[1], 200);
        var show = (await MakeSeriesAsync("pol-tv-run", [("Run Show", [2, 2])]))[0];
        foreach (var e in show.Episodes)
        {
            await AgeAsync(e, 200);
        }

        var client = await ClientAsync();

        // off: the preview works, the run does nothing, the API refuses
        var disabled = await Policy.RunAsync(CancellationToken.None);
        Assert.False(disabled.Ran);
        Assert.Equal(0, disabled.JobsQueued);
        using (var refused = await client.PostAsync("Jellyboost/Archive/Policy/Run", null))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        }

        Assert.Empty(await PolicyJobsAsync());
        var preview = await GetJsonAsync(client, "Jellyboost/Archive/Policy/Preview");
        Assert.False(preview.GetProperty("Enabled").GetBoolean());
        Assert.Equal(90, preview.GetProperty("MinAgeDays").GetInt32());
        Assert.Equal(60, preview.GetProperty("UnplayedDays").GetInt32());
        Assert.Equal("all", preview.GetProperty("Mode").GetString());
        var listed = preview.GetProperty("Candidates").EnumerateArray().Select(c => c.GetProperty("ItemId").AsGuid()).ToHashSet();
        Assert.Contains(movies[0].Item.Id, listed);
        Assert.DoesNotContain(movies[2].Item.Id, listed);
        Assert.Equal(preview.GetProperty("Candidates").EnumerateArray().Sum(c => c.GetProperty("Bytes").GetInt64()), preview.GetProperty("TotalBytes").GetInt64());
        Assert.Equal(0, preview.GetProperty("Excluded").GetArrayLength()); // only on request
        var withExcluded = await GetJsonAsync(client, "Jellyboost/Archive/Policy/Preview?includeExcluded=true");
        Assert.Contains(withExcluded.GetProperty("Excluded").EnumerateArray(), x => x.GetProperty("ItemId").AsGuid().Equals(movies[2].Item.Id) && x.GetProperty("Reason").GetString() == "too-new");
        Assert.Equal(withExcluded.GetProperty("Excluded").GetArrayLength(), withExcluded.GetProperty("ExcludedCount").GetInt32());

        // the web asks for camelCase
        using (var request = new HttpRequestMessage(HttpMethod.Get, "Jellyboost/Archive/Policy/Preview"))
        {
            request.Headers.TryAddWithoutValidation("Accept", "application/json; profile=\"CamelCase\"");
            using var camel = await client.SendAsync(request);
            var body = await camel.Content.ReadAsStringAsync();
            Assert.Contains("\"candidates\"", body, StringComparison.Ordinal);
            Assert.Contains("\"totalBytes\"", body, StringComparison.Ordinal);
        }

        // on: it queues what the preview listed, nothing else
        SetPolicy(c => c.PolicyEnabled = true);
        var expected = (await Policy.PreviewAsync(CancellationToken.None)).Candidates;
        Assert.True(expected.Count >= 3, "two movies and a season");
        var expectedItems = expected.SelectMany(c => c.Files).Select(f => f.ItemId).ToHashSet();

        using var gate = new HoldMover(Mover);
        using var ran = await client.PostAsync("Jellyboost/Archive/Policy/Run", null);
        Assert.True(ran.IsSuccessStatusCode, await ran.Content.ReadAsStringAsync());
        var result = JsonDocument.Parse(await ran.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(expected.Count, result.GetProperty("Items").GetInt32());
        Assert.Equal(expectedItems.Count, result.GetProperty("JobsQueued").GetInt32());
        var jobs = await PolicyJobsAsync();
        Assert.Equal(expectedItems, jobs.Select(j => j.ItemId).ToHashSet());
        Assert.All(jobs, j => Assert.Equal(ArchiveJob.KindArchive, j.Kind));

        // again, while they are queued: nothing new, and the preview no longer proposes them
        var again = await Policy.RunAsync(CancellationToken.None);
        Assert.True(again.Ran);
        Assert.Equal(0, again.JobsQueued);
        Assert.DoesNotContain(again.Evaluation.Candidates, c => c.Files.Any(f => expectedItems.Contains(f.ItemId)));
        Assert.Equal(jobs.Count, (await PolicyJobsAsync()).Count);
        Assert.Contains(again.Evaluation.Excluded, x => x.ItemId.Equals(movies[0].Item.Id) && x.Reason == "job-active");

        // and once archived, never again
        gate.Release();
        await WaitUntilAsync(async () => (await Store.ActiveAsync()).Count == 0, "the jobs to finish");
        Assert.All(expectedItems, id => Assert.Equal(StorageTier.Lts, Inventory.GetByItem(id)!.Tier));
        var after = await Policy.RunAsync(CancellationToken.None);
        Assert.Equal(0, after.JobsQueued);
        Assert.Equal(jobs.Count, (await PolicyJobsAsync()).Count);
    }

    [Fact]
    public async Task SelectingNeverTouchesLts()
    {
        var movies = await MakeMoviesAsync("pol-mv-lts", ["Already There (2001)", "Still Here (2002)"]);
        await AgeAsync(movies[0], 200);
        await AgeAsync(movies[1], 200);
        await Planner.EnqueueAsync(movies[0].Item, ArchiveJob.KindArchive, ArchiveJob.OriginManual, null, null, CancellationToken.None);
        await WaitUntilAsync(() => Inventory.GetByItem(movies[0].Item.Id) is { Tier: StorageTier.Lts }, "the archive");
        await WaitUntilAsync(async () => (await Store.ActiveAsync()).Count == 0, "the mover to be idle");
        await WaitUntilAsync(() => Mover.CurrentJobId.Equals(Guid.Empty), "the mover to be idle");
        var row = Inventory.GetByItem(movies[0].Item.Id)!;
        var client = await ClientAsync();

        _f.Log.Reset();
        using var atime = new AtimeWatch(row.LtsPath, _f.Lts);
        var ev = await Policy.PreviewAsync(CancellationToken.None);
        await GetAsync(client, "Jellyboost/Archive/Policy/Preview?includeExcluded=true");

        Assert.Contains(ev.Candidates, c => c.ItemId.Equals(movies[1].Item.Id));
        Assert.DoesNotContain(ev.Candidates, c => c.ItemId.Equals(movies[0].Item.Id));
        Assert.Empty(_f.Log.LtsHits);
        atime.AssertUntouched();
        Assert.Equal(0, _f.Log.Probes);
    }

    // ---------------------------------------------------------------- configuration

    [Fact]
    public void Configuration_OldFilesStillLoad_AndSettingsAreClamped()
    {
        const string old = "<?xml version=\"1.0\" encoding=\"utf-8\"?><ArchiveConfiguration><Enabled>true</Enabled><LtsRoot>/lts</LtsRoot><PrewarmMB>8</PrewarmMB></ArchiveConfiguration>";
        using var reader = new StringReader(old);
        var config = (JellyboostArchiveConfiguration)new XmlSerializer(typeof(JellyboostArchiveConfiguration)).Deserialize(reader)!;
        var settings = ArchivePolicySettings.From(config);
        Assert.False(settings.Enabled);
        Assert.Equal(90, settings.MinAgeDays);
        Assert.Equal(60, settings.UnplayedDays);
        Assert.Equal("all", settings.Mode);
        Assert.False(settings.UntilFree);
        Assert.Equal("/lts", config.LtsRoot);

        var odd = ArchivePolicySettings.From(new JellyboostArchiveConfiguration { PolicyEnabled = true, PolicyMinAgeDays = -3, PolicyUnplayedDays = -1, PolicyMode = "UNTILFREE", PolicyTargetFreePercent = 250 });
        Assert.True(odd.Enabled);
        Assert.Equal(0, odd.MinAgeDays);
        Assert.Equal(0, odd.UnplayedDays);
        Assert.True(odd.UntilFree);
        Assert.Equal(99, odd.TargetFreePercent);
        Assert.Equal("all", ArchivePolicySettings.From(new JellyboostArchiveConfiguration { PolicyMode = "nonsense" }).Mode);
    }

    [Fact]
    public async Task SavedSettings_ApplyWithoutRestart_AndTheScheduledTaskObeysThem()
    {
        var movies = await MakeMoviesAsync("pol-mv-task", ["Task One (2001)"]);
        await AgeAsync(movies[0], 200);
        var task = _f.Services.GetRequiredService<MediaBrowser.Model.Tasks.ITaskManager>().ScheduledTasks.Select(w => w.ScheduledTask).OfType<PolicyTask>().Single();
        Assert.Equal("Jellyboost", task.Category);
        Assert.Single(task.GetDefaultTriggers());

        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        Assert.Empty(await PolicyJobsAsync()); // off by default

        SetPolicy(c =>
        {
            c.PolicyEnabled = true;
            c.PolicyMinAgeDays = 100;
        });
        Assert.Equal(100, Policy.GetSettings().MinAgeDays);
        using var hold = new HoldMover(Mover);
        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        var job = Assert.Single(await PolicyJobsAsync(), j => j.ItemId.Equals(movies[0].Item.Id));
        Assert.Equal(ArchiveJob.OriginPolicy, job.Origin);
    }

    // ---------------------------------------------------------------- manual "mark as played"

    private async Task<(HttpClient Client, User User)> ApiUserAsync()
    {
        var client = await ClientAsync();
        return (client, Users.GetUserById(await UserIdAsync(client))!);
    }

    private static string WebDate() => Uri.EscapeDataString(DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

    private async Task<List<PlayedMark>> MarksOfAsync(params Guid[] itemIds)
    {
        await Marks.FlushAsync();
        var db = _f.Services.GetRequiredService<Jellyboost.Data.JellyboostDatabase>().CreateContext();
        await using (db)
        {
            return await db.PlayedMarks.AsNoTracking().Where(m => itemIds.Contains(m.ItemId)).ToListAsync();
        }
    }

    [Fact]
    public async Task ManualMark_IsNotAPlay_ButAMarkedMovieKeepsItsRealLastPlay()
    {
        var movies = await MakeMoviesAsync("pol-mv-marks", ["Marked Plain (2001)", "Marked Web (2002)", "Played Then Web Mark (2003)", "Played Then Plain Mark (2004)"]);
        foreach (var m in movies)
        {
            await AgeAsync(m, 200);
        }

        var (client, user) = await ApiUserAsync();
        var hundred = DateTime.UtcNow.AddDays(-100);
        PlayedAt(user, movies[2], hundred);
        PlayedAt(user, movies[3], hundred);

        await PostAsync(client, $"UserPlayedItems/{movies[0].Item.Id}?userId={user.Id}");
        await PostAsync(client, $"UserPlayedItems/{movies[1].Item.Id}?userId={user.Id}&datePlayed={WebDate()}");
        await PostAsync(client, $"UserPlayedItems/{movies[2].Item.Id}?userId={user.Id}&datePlayed={WebDate()}");
        await PostAsync(client, $"UserPlayedItems/{movies[3].Item.Id}?userId={user.Id}");

        // Jellyfin itself is untouched: the marked ones carry "now" (Next Up needs it), the plain mark of a played movie keeps its date
        Assert.True((DateTime.UtcNow - UserData.GetUserData(user, movies[0].Item)!.LastPlayedDate!.Value).Duration() < TimeSpan.FromMinutes(1));
        Assert.True((DateTime.UtcNow - UserData.GetUserData(user, movies[2].Item)!.LastPlayedDate!.Value).Duration() < TimeSpan.FromMinutes(1));
        Assert.True(UserData.GetUserData(user, movies[1].Item)!.Played);

        var marks = await MarksOfAsync(movies.Select(m => m.Item.Id).ToArray());
        Assert.Equal(3, marks.Count); // the plain mark of a played movie moved nothing: no mark
        Assert.Null(marks.Single(m => m.ItemId.Equals(movies[0].Item.Id)).PreviousLastPlayedDate);
        Assert.Null(marks.Single(m => m.ItemId.Equals(movies[1].Item.Id)).PreviousLastPlayedDate);
        Assert.True((marks.Single(m => m.ItemId.Equals(movies[2].Item.Id)).PreviousLastPlayedDate!.Value - hundred).Duration() < TimeSpan.FromSeconds(2));

        var e = await Policy.PreviewAsync(CancellationToken.None);
        foreach (var i in new[] { 0, 1 })
        {
            var never = Candidate(e, movies[i]);
            Assert.Equal("never-played", never.Reason);
            Assert.Null(never.LastPlayedAt);
        }

        foreach (var i in new[] { 2, 3 })
        {
            var idle = Candidate(e, movies[i]);
            Assert.Equal("idle", idle.Reason);
            Assert.Equal("100", idle.Detail);
            Assert.True((idle.LastPlayedAt!.Value - hundred).Duration() < TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task ManualMark_ThenRealPlayback_TheRealDateCounts()
    {
        var movies = await MakeMoviesAsync("pol-mv-marks-real", ["Marked Then Played (2001)", "Marked Then Finished (2002)"]);
        foreach (var m in movies)
        {
            await AgeAsync(m, 200);
        }

        var (client, user) = await ApiUserAsync();
        foreach (var m in movies)
        {
            await PostAsync(client, $"UserPlayedItems/{m.Item.Id}?userId={user.Id}&datePlayed={WebDate()}");
        }

        Assert.Equal(2, (await MarksOfAsync(movies.Select(m => m.Item.Id).ToArray())).Count);

        // a playback start moves the date on: that one is real
        var started = DateTime.UtcNow.AddSeconds(30);
        var data = UserData.GetUserData(user, movies[0].Item)!;
        data.LastPlayedDate = started;
        UserData.SaveUserData(user, movies[0].Item, data, UserDataSaveReason.PlaybackStart, CancellationToken.None);

        // the finish of a play that never started in this process leaves the mark's date alone: still a mark
        data = UserData.GetUserData(user, movies[1].Item)!;
        UserData.SaveUserData(user, movies[1].Item, data, UserDataSaveReason.PlaybackFinished, CancellationToken.None);

        var marks = await MarksOfAsync(movies.Select(m => m.Item.Id).ToArray());
        Assert.Equal(movies[1].Item.Id, Assert.Single(marks).ItemId); // Guid compared by Equal

        var e = await Policy.PreviewAsync(CancellationToken.None);
        var played = Excluded(e, movies[0]);
        Assert.Equal("recently-played", played.Reason);
        Assert.True((played.LastPlayedAt!.Value - started).Duration() < TimeSpan.FromSeconds(2));
        Assert.Null(Candidate(e, movies[1]).LastPlayedAt);
    }

    [Fact]
    public async Task ManualMark_ThenUnmark_TheMarkIsGone()
    {
        var movies = await MakeMoviesAsync("pol-mv-marks-undo", ["Marked And Unmarked (2001)"]);
        await AgeAsync(movies[0], 200);
        var (client, user) = await ApiUserAsync();

        await PostAsync(client, $"UserPlayedItems/{movies[0].Item.Id}?userId={user.Id}&datePlayed={WebDate()}");
        Assert.Single(await MarksOfAsync(movies[0].Item.Id));

        using var response = await client.DeleteAsync($"UserPlayedItems/{movies[0].Item.Id}?userId={user.Id}");
        Assert.True(response.IsSuccessStatusCode);
        Assert.Empty(await MarksOfAsync(movies[0].Item.Id));
        Assert.False(UserData.GetUserData(user, movies[0].Item)!.Played);

        var e = await Policy.PreviewAsync(CancellationToken.None);
        Assert.Null(Candidate(e, movies[0]).LastPlayedAt);
    }

    [Fact]
    public async Task ManualMark_OfASeason_IsRecordedInBulk_AndNextUpStillWorks()
    {
        var shows = await MakeSeriesAsync("pol-tv-marks", [("Bulk Marked", [120, 2])]);
        foreach (var ep in shows[0].Episodes)
        {
            await AgeAsync(ep, 200);
        }

        var (client, user) = await ApiUserAsync();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await PostAsync(client, $"UserPlayedItems/{shows[0].Seasons[0]}?userId={user.Id}&datePlayed={WebDate()}");
        var marks = await MarksOfAsync(shows[0].Episodes.Select(ep => ep.Id).ToArray());
        watch.Stop();

        var first = shows[0].Episodes.Where(ep => ep.ParentIndexNumber == 1).ToList();
        Assert.Equal(120, first.Count);
        Assert.Equal(120, marks.Count);
        Assert.All(marks, m => Assert.Null(m.PreviousLastPlayedDate));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "bulk mark took " + watch.Elapsed);

        // Jellyfin still has dates on the marked episodes: Next Up is season 2 episode 1
        var next = shows[0].Episodes.Single(ep => ep.ParentIndexNumber == 2 && ep.IndexNumber == 1);
        var nextUp = await GetAsync(client, $"Shows/NextUp?userId={user.Id}&seriesId={shows[0].SeriesId}");
        Assert.Contains(next.Id.ToString("N"), nextUp, StringComparison.OrdinalIgnoreCase);

        var e = await Policy.PreviewAsync(CancellationToken.None);
        var season = Assert.Single(e.Candidates, c => c.ItemId.Equals(shows[0].Seasons[0]));
        Assert.Equal("never-played", season.Reason);
        Assert.Null(season.LastPlayedAt);
        Assert.Equal("next-up", Excluded(e, shows[0].Seasons[1]).Reason);
    }

    // ---------------------------------------------------------------- helpers

    private static void MarkPlayed(UserItemData d, DateTime at)
    {
        d.Played = true;
        d.PlayCount = 1;
        d.LastPlayedDate = at;
    }

    private static void MarkPaused(UserItemData d, DateTime at)
    {
        d.PlaybackPositionTicks = TimeSpan.FromMinutes(10).Ticks;
        d.LastPlayedDate = at;
    }

    private static void TouchRow(StorageTier r, int days)
    {
        r.LastAccess = DateTime.UtcNow.AddDays(days);
        r.MovedAt = DateTime.UtcNow.AddDays(days);
    }

    private async Task<List<ArchiveJob>> PolicyJobsAsync()
        => (await Store.ListAsync(null, 0, 500)).Jobs.Where(j => j.Origin == ArchiveJob.OriginPolicy && j.State != ArchiveJob.Cancelled && j.CreatedAt >= _started).ToList();

    private static PolicyUnit Candidate(PolicyEvaluation e, MovieRef movie) => Assert.Single(e.Candidates, c => c.ItemId.Equals(movie.Item.Id));

    private static PolicyUnit Excluded(PolicyEvaluation e, MovieRef movie) => Excluded(e, movie.Item.Id);

    private static PolicyUnit Excluded(PolicyEvaluation e, Guid id) => Assert.Single(e.Excluded, c => c.ItemId.Equals(id));

    private void SetPolicy(Action<JellyboostArchiveConfiguration> change)
    {
        var config = _f.Services.GetRequiredService<IServerConfigurationManager>();
        var c = new JellyboostArchiveConfiguration();
        change(c);
        config.SaveConfiguration(JellyboostArchiveConfiguration.Key, c);
    }

    private async Task AgeAsync(MovieRef movie, int days) => await AgeAsync(movie.Item, days);

    private async Task AgeAsync(BaseItem item, int days)
    {
        item.DateCreated = DateTime.UtcNow.AddDays(-days);
        await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        _aged.Add(item.Id);
    }

    private void PlayedAt(User user, MovieRef movie, DateTime at) => PlayedAt(user, movie.Item, at);

    private void PlayedAt(User user, BaseItem item, DateTime at)
        => Save(user, item, d => MarkPlayed(d, at));

    private void Favorite(BaseItem item) => Save(Admin, item, d => d.IsFavorite = true);

    private void Save(User user, BaseItem item, Action<UserItemData> change)
    {
        var data = UserData.GetUserData(user, item) ?? new UserItemData { Key = item.GetUserDataKeys()[0] };
        change(data);
        UserData.SaveUserData(user, item, data, UserDataSaveReason.Import, CancellationToken.None); // Import: no trigger reacts
    }

    private Task<List<MovieRef>> MakeMoviesAsync(string library, string[] titles)
        => MakeMoviesAsync(library, titles.Select((t, i) => (t, 50_000 + (i * 1000))).ToArray());

    private async Task<List<MovieRef>> MakeMoviesAsync(string library, (string Title, int Size)[] specs)
    {
        var root = await AddLibraryAsync(library, CollectionTypeOptions.movies, "Movie");
        foreach (var (title, size) in specs)
        {
            Fake(Path.Combine(root, title, title + ".mkv"), size);
        }

        await ScanAsync();
        var list = new List<MovieRef>();
        foreach (var (title, _) in specs)
        {
            var path = Path.Combine(root, title, title + ".mkv");
            var movie = Assert.IsType<Movie>(Library.FindByPath(path, false));
            await SeedStreamsAsync(movie);
            list.Add(new MovieRef(movie, path, await File.ReadAllBytesAsync(path)));
        }

        return list;
    }

    private async Task<List<Show>> MakeSeriesAsync(string library, (string Name, int[] EpisodesPerSeason)[] specs)
    {
        var root = await AddLibraryAsync(library, CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
        foreach (var (name, seasons) in specs)
        {
            for (var s = 1; s <= seasons.Length; s++)
            {
                for (var e = 1; e <= seasons[s - 1]; e++)
                {
                    Fake(Path.Combine(root, name, $"Season {s:00}", $"{name} S{s:00}E{e:00}.mkv"), 10_000 + (s * 100) + e);
                }
            }
        }

        await ScanAsync();
        var list = new List<Show>();
        foreach (var (name, seasons) in specs)
        {
            var series = Assert.IsType<Series>(Library.FindByPath(Path.Combine(root, name), true));
            var episodes = new List<Episode>();
            var seasonIds = new List<Guid>();
            for (var s = 1; s <= seasons.Length; s++)
            {
                for (var e = 1; e <= seasons[s - 1]; e++)
                {
                    var path = Path.Combine(root, name, $"Season {s:00}", $"{name} S{s:00}E{e:00}.mkv");
                    var episode = Assert.IsType<Episode>(Library.FindByPath(path, false));
                    await SeedStreamsAsync(episode);
                    episodes.Add(episode);
                    if (e == 1)
                    {
                        seasonIds.Add(episode.SeasonId);
                    }
                }
            }

            list.Add(new Show(series.Id, seasonIds, episodes));
        }

        return list;
    }

    private async Task WaitUntilAsync(Func<bool> condition, string what) => await WaitUntilAsync(() => Task.FromResult(condition()), what);

    private async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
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

        var jobs = string.Join("\n", (await Store.ListAsync(null, 0, 20)).Jobs.Select(j => $"  {j.Kind} {j.Title} {j.State} {j.Origin} attempts={j.Attempts} error={j.LastError}"));
        Assert.Fail("Timed out waiting for " + what + "\njobs:\n" + jobs);
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
        => JsonDocument.Parse(await GetAsync(client, url)).RootElement.Clone();

    private sealed record Show(Guid SeriesId, List<Guid> Seasons, List<Episode> Episodes);

    /// <summary>Keeps the mover from starting any job until released, so queued jobs can be looked at.</summary>
    private sealed class HoldMover : IDisposable
    {
        private readonly ArchiveMover _mover;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HoldMover(ArchiveMover mover)
        {
            _mover = mover;
            mover.PausePoint = async (p, ct) =>
            {
                if (p.Name is MoverPoints.ArchiveStart)
                {
                    await _release.Task.WaitAsync(ct);
                }
            };
        }

        public void Release() => _release.TrySetResult();

        public void Dispose()
        {
            _release.TrySetResult();
            _mover.PausePoint = null;
        }
    }
}
