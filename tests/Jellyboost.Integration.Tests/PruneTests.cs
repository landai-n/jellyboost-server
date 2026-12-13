#pragma warning disable RS0030 // Guid equality reads best in assertions on ids
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyboost.Abstractions;
using Jellyboost.Archive;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Jellyboost.Discover.Configuration;
using Jellyboost.Prune;
using Jellyboost.Prune.Configuration;
using Jellyfin.Data;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Server.Integration.Tests;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>The archive server with a scriptable watchlist standing in for Discover requests.</summary>
public sealed class PruneFactory : ArchiveFactory
{
    public FakeWatchlist Watchlist { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => services.AddSingleton<IArchiveWatchlistSource>(Watchlist));
    }
}

/// <summary>
/// Phase 6: automatic pruning ("Leaving Jellyboost soon"). Volumes are simulated (2 x 1 MB, STS and LTS), titles are about 50 KB,
/// so the thresholds can be crossed exactly. Every test builds its own library and puts its items back to "added now" afterwards.
/// </summary>
[Collection("Archive")]
public sealed class PruneTests : ArchiveTestBase, IClassFixture<PruneFactory>, IAsyncLifetime
{
    private const long VolumeBytes = 1_000_000;
    private readonly PruneFactory _pf;
    private readonly List<Guid> _aged = new();
    private readonly List<string> _libraries = new();

    public PruneTests(PruneFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
        _pf = factory;
    }

    private ArchivePolicy ArchivePolicyService => _f.Services.GetRequiredService<ArchivePolicy>();

    private PruneService Prune => _f.Services.GetRequiredService<PruneService>();

    private PruneNoticeStore Notices => _f.Services.GetRequiredService<PruneNoticeStore>();

    private ArchiveMover Mover => _f.Services.GetRequiredService<ArchiveMover>();

    private IUserManager Users => _f.Services.GetRequiredService<IUserManager>();

    private IUserDataManager UserData => _f.Services.GetRequiredService<IUserDataManager>();

    private User Admin => Users.GetUsers().First(u => u.HasPermission(PermissionKind.IsAdministrator));

    public async Task InitializeAsync()
    {
        await ClientAsync();
        await ClearNoticesAsync();
        SetConfig(_ => { });
    }

    public async Task DisposeAsync()
    {
        Mover.DeferredDeletesPaused = false;
        foreach (var id in _aged)
        {
            if (Library.GetItemById(id) is { } item)
            {
                item.DateCreated = DateTime.UtcNow;
                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
            }
        }

        // a library emptied by pruning would look unmounted to the next test
        foreach (var name in _libraries)
        {
            try
            {
                await Library.RemoveVirtualFolder(name, false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _out.WriteLine("Could not remove library " + name + ": " + ex.Message);
            }
        }

        _pf.Watchlist.Entries.Clear();
        _f.Disk.Volumes.Clear();
        _f.Grab.Reset();
        await ClearNoticesAsync();
        SetConfig(_ => { });
    }

    // ---------------------------------------------------------------- thresholds and hysteresis

    [Fact]
    public async Task Thresholds_NothingAboveTheLowMark_TitlesBelowIt()
    {
        var movies = await MakeMoviesAsync("pr-mv-thresholds", ["A (2001)", "B (2002)", "C (2003)", "D (2004)", "E (2005)", "F (2006)"]);
        await AgeAllAsync(movies, 300);
        SetConfig(c => c.Enabled = true);

        SetSpace(freePercent: 11);
        var calm = await Prune.RunAsync(false, CancellationToken.None);
        Assert.True(calm.Ran);
        Assert.Equal(0, calm.Announced);
        var preview = await Prune.PreviewAsync(CancellationToken.None);
        Assert.False(preview.Plan.Active);
        Assert.Empty(preview.Plan.WouldAnnounce);
        Assert.NotEmpty(preview.NextInLine); // the dashboard still shows who is next

        SetSpace(freePercent: 9);
        var preview2 = await Prune.PreviewAsync(CancellationToken.None);
        Assert.True(preview2.Plan.Active);
        Assert.True(preview2.Plan.WouldAnnounce.Sum(u => u.Bytes) >= 0.06 * 2 * VolumeBytes, "enough to go from 9% back to 15%");
        Assert.Empty(await Notices.PendingAsync(CancellationToken.None)); // the preview changes nothing

        var run = await Prune.RunAsync(false, CancellationToken.None);
        var pending = await Notices.PendingAsync(CancellationToken.None);
        Assert.Equal(run.Announced, pending.Count);
        Assert.Equal(preview2.Plan.WouldAnnounce.Select(u => u.ItemId), pending.OrderBy(n => preview2.Plan.WouldAnnounce.ToList().FindIndex(u => u.ItemId == n.ItemId)).Select(n => n.ItemId));
        Assert.All(pending, n => Assert.True((n.PruneAt - n.AnnouncedAt).TotalDays is > 6.99 and < 7.01));
    }

    [Fact]
    public async Task Disabled_ByDefault_DoesNothing()
    {
        var movies = await MakeMoviesAsync("pr-mv-off", ["Off (2001)"]);
        await AgeAllAsync(movies, 300);
        SetSpace(freePercent: 1);

        var run = await Prune.RunAsync(false, CancellationToken.None);

        Assert.False(run.Ran);
        Assert.Empty(await Notices.PendingAsync(CancellationToken.None));
        Assert.True((await Prune.PreviewAsync(CancellationToken.None)).Plan.Active, "the preview works while it is off");
    }

    [Fact]
    public async Task SwitchedOff_WithdrawsWhatWasAnnounced()
    {
        var movies = await MakeMoviesAsync("pr-mv-switch", ["S1 (2001)", "S2 (2002)", "S3 (2003)"]);
        await AgeAllAsync(movies, 300);
        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 1);
        await Prune.RunAsync(false, CancellationToken.None);
        Assert.NotEmpty(await Notices.PendingAsync(CancellationToken.None));

        SetConfig(c => c.Enabled = false);
        var off = await Prune.RunAsync(false, CancellationToken.None, DateTime.UtcNow.AddDays(8));

        Assert.False(off.Ran);
        Assert.True(off.Withdrawn > 0);
        Assert.Empty(await Notices.PendingAsync(CancellationToken.None));
        Assert.All(await Notices.AllAsync(CancellationToken.None), n => Assert.Equal("disabled", n.Reason));
        Assert.All(movies, m => Assert.True(File.Exists(m.Path)));
    }

    [Fact]
    public async Task Hysteresis_AnnouncedBytesCountAsFreed_NoStartBetweenTheMarks_RecoveryWithdraws()
    {
        var movies = await MakeMoviesAsync("pr-mv-hyst", ["H1 (2001)", "H2 (2002)", "H3 (2003)", "H4 (2004)", "H5 (2005)", "H6 (2006)", "H7 (2007)", "H8 (2008)"]);
        await AgeAllAsync(movies, 300);
        SetConfig(c => c.Enabled = true);

        // between the marks and nothing announced: pruning does not start
        SetSpace(freePercent: 12);
        Assert.Equal(0, (await Prune.RunAsync(false, CancellationToken.None)).Announced);

        // under the low mark: enough titles for the target, once
        SetSpace(freePercent: 8);
        var first = await Prune.RunAsync(false, CancellationToken.None);
        Assert.True(first.Announced > 0);
        var count = (await Notices.PendingAsync(CancellationToken.None)).Count;
        var again = await Prune.RunAsync(false, CancellationToken.None);
        Assert.Equal(0, again.Announced); // a second pass does not pile on

        // announced and still between the marks: the episode goes on, but what is announced already covers it
        SetSpace(freePercent: 12);
        Assert.Equal(0, (await Prune.RunAsync(false, CancellationToken.None)).Announced);
        Assert.Equal(count, (await Notices.PendingAsync(CancellationToken.None)).Count);

        // space is back above the target: the notices are withdrawn
        SetSpace(freePercent: 16);
        var recovered = await Prune.RunAsync(false, CancellationToken.None);
        Assert.Equal(count, recovered.Withdrawn);
        Assert.Empty(await Notices.PendingAsync(CancellationToken.None));
        var log = await Notices.AllAsync(CancellationToken.None);
        Assert.All(log, n =>
        {
            Assert.Equal(PruneNotice.CancelledBySystem, n.State);
            Assert.Equal("space-recovered", n.Reason);
        });
        Assert.All(movies, m => Assert.True(File.Exists(m.Path)));
    }

    [Fact]
    public async Task TotalSpace_IsStsPlusLts_AndReadsNoFile()
    {
        var movies = await MakeMoviesAsync("pr-mv-total", ["T1 (2001)", "T2 (2002)", "T3 (2003)", "T4 (2004)", "T5 (2005)"]);
        await AgeAllAsync(movies, 300);
        SetConfig(c => c.Enabled = true);

        // STS is nearly full, LTS is empty: together they are above the low mark
        SetSpace(stsFree: 50_000, ltsFree: 950_000);
        var calm = await Prune.PreviewAsync(CancellationToken.None);
        Assert.Equal(2 * VolumeBytes, calm.Space.TotalBytes);
        Assert.Equal(1_000_000, calm.Space.FreeBytes);
        Assert.False(calm.Plan.Active);

        // both full: below
        SetSpace(stsFree: 50_000, ltsFree: 50_000);
        Assert.True((await Prune.PreviewAsync(CancellationToken.None)).Plan.Active);
    }

    // ---------------------------------------------------------------- order and protections

    [Fact]
    public async Task Order_OldestRealPlayFirst_ThenAddedDate_MarkedAsPlayedIsNotAPlay()
    {
        var movies = await MakeMoviesAsync("pr-mv-order", ["Played Old A (2001)", "Never Played B (2002)", "Played Recently C (2003)", "Only Marked D (2004)", "Played Old E (2005)"]);
        var (a, b, c, d, e) = (movies[0], movies[1], movies[2], movies[3], movies[4]);
        await AgeAsync(a.Item, 300);
        await AgeAsync(b.Item, 250);
        await AgeAsync(c.Item, 400);
        await AgeAsync(d.Item, 220);
        await AgeAsync(e.Item, 200);
        var hundred = DateTime.UtcNow.AddDays(-100);
        PlayedAt(Admin, a.Item, hundred);
        PlayedAt(Admin, e.Item, hundred);
        PlayedAt(Admin, c.Item, DateTime.UtcNow.AddDays(-10));
        var client = await ClientAsync();
        await PostAsync(client, $"UserPlayedItems/{d.Item.Id}?userId={Admin.Id}"); // a click on "mark as played"
        SetSpace(freePercent: 1);

        var preview = await Prune.PreviewAsync(CancellationToken.None);

        // a title nobody played is as old as its added date; the same last play is told apart by the added date
        var order = preview.Plan.WouldAnnounce.Select(u => u.ItemId).ToList();
        Assert.Equal([b.Item.Id, d.Item.Id, a.Item.Id, e.Item.Id, c.Item.Id], order);
        Assert.Null(preview.Plan.WouldAnnounce.Single(u => u.ItemId == d.Item.Id).LastPlayedAt);
        Assert.NotNull(preview.Plan.WouldAnnounce.Single(u => u.ItemId == a.Item.Id).LastPlayedAt);
    }

    [Fact]
    public async Task Protections_Favorite_Watching_Request_TooNew_AreNeverCandidates()
    {
        var movies = await MakeMoviesAsync("pr-mv-protect", ["Plain (2001)", "Loved (2002)", "Watching (2003)", "Requested (2004)", "Brand New (2005)"]);
        var shows = await MakeSeriesAsync("pr-tv-protect", [("Series Loved", [2, 2]), ("Season Next", [2, 2]), ("Series Plain", [2, 2])]);
        await AgeAllAsync(movies.Take(4).ToList(), 300);
        await AgeAsync(movies[4].Item, 10);
        foreach (var episode in shows.SelectMany(s => s.Episodes))
        {
            await AgeAsync(episode, 300);
        }

        Favorite(movies[1].Item);
        Favorite(Library.GetItemById(shows[0].SeriesId)!);
        Save(Admin, movies[2].Item, d => MarkPaused(d, DateTime.UtcNow.AddDays(-3)));
        _pf.Watchlist.Entries.Add(new ArchiveWatchlistEntry(movies[3].Item.Id, "request", "someone"));
        // Next Up: the first season of "Season Next" was watched, so season 2 is next in line
        foreach (var episode in shows[1].Episodes.Where(e => e.ParentIndexNumber == 1))
        {
            PlayedAt(Admin, episode, DateTime.UtcNow.AddDays(-5));
        }

        SetSpace(freePercent: 1);
        var preview = await Prune.PreviewAsync(CancellationToken.None);

        string? ReasonOf(Guid id) => preview.Excluded.FirstOrDefault(u => u.ItemId == id)?.Reason;
        Assert.Contains(preview.Plan.WouldAnnounce, u => u.ItemId == movies[0].Item.Id);
        Assert.Equal("favorite", ReasonOf(movies[1].Item.Id));
        Assert.Equal("in-progress", ReasonOf(movies[2].Item.Id));
        Assert.Equal("request", ReasonOf(movies[3].Item.Id));
        Assert.Equal("too-new", ReasonOf(movies[4].Item.Id));
        Assert.Equal("favorite-series", ReasonOf(shows[0].Seasons[0]));
        Assert.Equal("favorite-series", ReasonOf(shows[0].Seasons[1]));
        Assert.Equal("next-up", ReasonOf(shows[1].Seasons[1]));
        Assert.Contains(preview.Plan.WouldAnnounce, u => u.ItemId == shows[2].Seasons[0]); // a series loses its seasons one by one
        Assert.Contains(preview.Plan.WouldAnnounce, u => u.ItemId == shows[2].Seasons[1]);
    }

    // ---------------------------------------------------------------- keep

    [Fact]
    public async Task Keep_PicksTheNextCandidate_WithAFullCountdown_AndUndoRestoresTheFirst()
    {
        var movies = await MakeMoviesAsync("pr-mv-keep", ["K1 (2001)", "K2 (2002)", "K3 (2003)", "K4 (2004)"]);
        for (var i = 0; i < movies.Count; i++)
        {
            await AgeAsync(movies[i].Item, 400 - (i * 10)); // K1 is the oldest, K4 the youngest
        }

        SetConfig(c => c.Enabled = true);
        SetSpace(stsFree: 99_500, ltsFree: 99_500); // 9.95%: the target needs 101 KB more, which is exactly two titles
        await Prune.RunAsync(false, CancellationToken.None);
        var pending = await Notices.PendingAsync(CancellationToken.None);
        Assert.Equal([movies[0].Item.Id, movies[1].Item.Id], pending.Select(n => n.ItemId).OrderBy(id => movies.FindIndex(m => m.Item.Id == id)));
        var first = pending.Single(n => n.ItemId == movies[0].Item.Id);
        await Notices.UpdateAsync(first.Id, n => n.PruneAt = DateTime.UtcNow.AddDays(1), CancellationToken.None); // almost due

        var keep = await Prune.KeepAsync(first.Id, Admin.Id, CancellationToken.None);

        Assert.Equal("kept", keep.Outcome);
        Assert.Equal(PruneNotice.Kept, keep.Notice!.State);
        Assert.Equal(Admin.Id, keep.Notice.ResolvedBy);
        Assert.Equal(Admin.Username, keep.Notice.ResolvedByName);
        var replacement = Assert.Single(keep.Replacements);
        Assert.Equal(movies[2].Item.Id, replacement.ItemId); // the next one in line
        Assert.Equal(first.Id, replacement.ReplacesNoticeId);
        Assert.True((replacement.PruneAt - DateTime.UtcNow).TotalDays is > 6.99 and < 7.01, "a fresh, full countdown");
        var now = await Notices.PendingAsync(CancellationToken.None);
        Assert.Equal(2, now.Count);
        Assert.DoesNotContain(now, n => n.ItemId == movies[0].Item.Id);
        Assert.Equal("already-kept", (await Prune.KeepAsync(first.Id, Admin.Id, CancellationToken.None)).Outcome);

        // kept titles are protected
        var preview = await Prune.PreviewAsync(CancellationToken.None);
        Assert.Equal("kept", preview.Excluded.Single(u => u.ItemId == movies[0].Item.Id).Reason);
        Assert.Equal(Admin.Username, preview.Excluded.Single(u => u.ItemId == movies[0].Item.Id).Detail);

        // a misclick: undo
        var undone = await Prune.UndoKeepAsync(first.Id, CancellationToken.None);
        Assert.Equal("undone", undone.Outcome);
        Assert.Equal(PruneNotice.Pending, undone.Notice!.State);
        Assert.True(undone.Notice.PruneAt >= DateTime.UtcNow.AddHours(23));
        var after = await Notices.PendingAsync(CancellationToken.None);
        Assert.Equal([movies[0].Item.Id, movies[1].Item.Id], after.Select(n => n.ItemId).OrderBy(id => movies.FindIndex(m => m.Item.Id == id)));
        Assert.Equal("keep-undone", (await Notices.GetAsync(replacement.Id, CancellationToken.None))!.Reason);
        Assert.Equal("not-kept", (await Prune.UndoKeepAsync(first.Id, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Kept_LastsUntilWatchedAgain_OrSixMonths()
    {
        var movies = await MakeMoviesAsync("pr-mv-kept-life", ["L1 (2001)", "L2 (2002)", "L3 (2003)"]);
        await AgeAllAsync(movies, 400);
        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 1);
        await Prune.RunAsync(false, CancellationToken.None);
        var notices = await Notices.PendingAsync(CancellationToken.None);
        var target = notices.First();
        await Prune.KeepAsync(target.Id, Admin.Id, CancellationToken.None);
        Assert.Equal("kept", (await Prune.PreviewAsync(CancellationToken.None)).Excluded.Single(u => u.ItemId == target.ItemId).Reason);

        // watched after the keep: protected as "recently played" is the archive's business; here the keep simply lapses
        var movie = movies.Single(m => m.Item.Id == target.ItemId).Item;
        PlayedAt(Admin, movie, DateTime.UtcNow.AddDays(-30));
        await Notices.UpdateAsync(target.Id, n => n.ResolvedAt = DateTime.UtcNow.AddDays(-60), CancellationToken.None);
        var played = await Prune.PreviewAsync(CancellationToken.None);
        Assert.DoesNotContain(played.Excluded, u => u.ItemId == target.ItemId && u.Reason == "kept");
        Assert.Contains(played.Plan.WouldAnnounce.Concat(played.NextInLine), u => u.ItemId == target.ItemId);

        // six months without a play: the keep lapses too
        Save(Admin, movie, d => d.LastPlayedDate = null);
        await Notices.UpdateAsync(target.Id, n => n.ResolvedAt = DateTime.UtcNow.AddDays(-200), CancellationToken.None);
        var old = await Prune.PreviewAsync(CancellationToken.None);
        Assert.DoesNotContain(old.Excluded, u => u.ItemId == target.ItemId && u.Reason == "kept");
    }

    // ---------------------------------------------------------------- prune day

    [Fact]
    public async Task PruneDay_ReChecksEveryRule_ThenDeletes_AndKeepsTheWatchHistory()
    {
        var movies = await MakeMoviesAsync("pr-mv-day", ["D1 (2001)", "D2 (2002)", "D3 (2003)", "D4 (2004)", "D5 (2005)"]);
        await AgeAllAsync(movies, 300);
        PlayedAt(Admin, movies[4].Item, DateTime.UtcNow.AddDays(-250));
        var userDataKey = movies[4].Item.GetUserDataKeys()[0];
        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 1);
        await Prune.RunAsync(false, CancellationToken.None);
        var pending = await Notices.PendingAsync(CancellationToken.None);
        Assert.True(pending.Count >= 4);
        var byMovie = movies.ToDictionary(m => m.Item.Id);

        // nothing is due yet
        var early = await Prune.RunAsync(false, CancellationToken.None);
        Assert.Equal(0, early.Pruned);

        // in the meantime: a favourite, a request and a paused film
        var announced = pending.Select(n => byMovie[n.ItemId]).ToList();
        Favorite(announced[0].Item);
        _pf.Watchlist.Entries.Add(new ArchiveWatchlistEntry(announced[1].Item.Id, "request", "someone"));
        Save(Admin, announced[2].Item, d => MarkPaused(d, DateTime.UtcNow.AddDays(-1)));
        var protectedCount = 3;
        _f.Grab.Reset();

        SetSpace(freePercent: 1);
        var day = await Prune.RunAsync(false, CancellationToken.None, DateTime.UtcNow.AddDays(8));

        Assert.Equal(protectedCount, day.Withdrawn);
        Assert.Equal(pending.Count - protectedCount, day.Pruned);
        var log = await Notices.AllAsync(CancellationToken.None);
        Assert.Equal("favorite", log.Single(n => n.ItemId == announced[0].Item.Id && n.State == PruneNotice.CancelledBySystem).Reason);
        Assert.Equal("request", log.Single(n => n.ItemId == announced[1].Item.Id && n.State == PruneNotice.CancelledBySystem).Reason);
        Assert.Equal("in-progress", log.Single(n => n.ItemId == announced[2].Item.Id && n.State == PruneNotice.CancelledBySystem).Reason);
        for (var i = 0; i < announced.Count; i++)
        {
            Assert.Equal(i < protectedCount, File.Exists(announced[i].Path));
            Assert.Equal(i < protectedCount, Library.GetItemById(announced[i].Item.Id) is not null);
        }

        var pruned = log.Where(n => n.State == PruneNotice.Pruned).ToList();
        Assert.All(pruned, n => Assert.True(n.FreedBytes > 0));
        Assert.Contains("prune-delete", _f.Grab.Calls); // jellyboost-grab deletes and stops wanting it; the title stays known
        Assert.DoesNotContain("restore", _f.Grab.Calls);

        // watch history stays: Jellyfin keeps the user data of the removed item (it comes back with the title)
        Assert.Contains(pruned, n => n.ItemId == movies[4].Item.Id);
        var db = await _f.Services.GetRequiredService<IDbContextFactory<JellyfinDbContext>>().CreateDbContextAsync();
        await using (db)
        {
            Assert.True(await db.UserData.AnyAsync(d => d.CustomDataKey == userDataKey && d.Played));
        }
    }

    [Fact]
    public async Task GrabDown_PostponesTheDeletion_UntilItIsBack()
    {
        var movies = await MakeMoviesAsync("pr-mv-grab", ["R1 (2001)", "R2 (2002)", "R3 (2003)"]);
        await AgeAllAsync(movies, 300);
        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 1);
        await Prune.RunAsync(false, CancellationToken.None);
        var pending = await Notices.PendingAsync(CancellationToken.None);
        Assert.NotEmpty(pending);
        _f.Grab.Reset();
        _f.Grab.Down = true;

        var day = await Prune.RunAsync(false, CancellationToken.None, DateTime.UtcNow.AddDays(8));

        Assert.Equal(0, day.Pruned);
        Assert.True(day.Postponed >= 1);
        Assert.All(movies, m => Assert.True(File.Exists(m.Path), "never delete what jellyboost-grab still tracks"));
        Assert.DoesNotContain("prune-delete", _f.Grab.Calls);
        var still = await Notices.PendingAsync(CancellationToken.None);
        Assert.Equal(pending.Count, still.Count);
        Assert.Equal("grab-unreachable", still.First().Note);

        _f.Grab.Reset();
        var retry = await Prune.RunAsync(false, CancellationToken.None, DateTime.UtcNow.AddDays(9));
        Assert.Equal(pending.Count, retry.Pruned);
        Assert.Empty(await Notices.PendingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Caps_LimitWhatIsAnnouncedAndPruned_UntilAnAdministratorConfirms()
    {
        var movies = await MakeMoviesAsync("pr-mv-caps", ["C1 (2001)", "C2 (2002)", "C3 (2003)", "C4 (2004)", "C5 (2005)"]);
        await AgeAllAsync(movies, 300);
        SetConfig(c =>
        {
            c.Enabled = true;
            c.MaxTitlesPerNight = 2;
        });
        SetSpace(freePercent: 1);

        var run = await Prune.RunAsync(false, CancellationToken.None);
        Assert.True(run.Announced == 2, "blocked: " + run.Blocked);
        Assert.True(run.CapReached);
        var preview = await Prune.PreviewAsync(CancellationToken.None);
        Assert.True(preview.Plan.CapReached);
        Assert.Empty(preview.Plan.WouldAnnounce);

        var confirmed = await Prune.RunAsync(true, CancellationToken.None);
        Assert.True(confirmed.Announced >= 3);

        // the same on the day: 2 per night, the rest wait for a confirmation
        var pending = await Notices.PendingAsync(CancellationToken.None);
        var day = await Prune.RunAsync(false, CancellationToken.None, DateTime.UtcNow.AddDays(8));
        Assert.Equal(2, day.Pruned);
        Assert.Equal(pending.Count - 2, day.WaitingForConfirmation);
        var rest = await Prune.RunAsync(true, CancellationToken.None, DateTime.UtcNow.AddDays(8));
        Assert.Equal(pending.Count - 2, rest.Pruned);
    }

    [Fact]
    public async Task Caps_Gigabytes()
    {
        var root = await AddLibraryAsync("pr-mv-gb", CollectionTypeOptions.movies, "Movie");
        _libraries.Add("pr-mv-gb");
        var big = Path.Combine(root, "Big (2001)", "Big (2001).mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(big)!);
        await using (var stream = File.Create(big))
        {
            stream.SetLength(1536L * 1024 * 1024); // 1.5 GB, sparse
        }

        var small = Fake(Path.Combine(root, "Small (2002)", "Small (2002).mkv"), 60_000);
        await ScanAsync();
        var bigMovie = Assert.IsType<Movie>(Library.FindByPath(big, false));
        var smallMovie = Assert.IsType<Movie>(Library.FindByPath(small, false));
        await AgeAsync(bigMovie, 400);
        await AgeAsync(smallMovie, 300);
        SetConfig(c =>
        {
            c.Enabled = true;
            c.MaxGigabytesPerNight = 1;
        });
        SetSpace(freePercent: 1);

        await Prune.RunAsync(false, CancellationToken.None);

        var pending = await Notices.PendingAsync(CancellationToken.None);
        Assert.DoesNotContain(pending, n => n.ItemId == bigMovie.Id); // 1.5 GB is over the 1 GB limit
        Assert.Contains(pending, n => n.ItemId == smallMovie.Id);
    }

    // ---------------------------------------------------------------- archived titles

    [Fact]
    public async Task ArchivedTitles_PlanWithoutReadingLts_AndTheirDeletesAreBatchedInTheQueue()
    {
        var movies = await MakeMoviesAsync("pr-mv-lts", ["Cold A (2001)", "Cold B (2002)", "Warm C (2003)"]);
        await AgeAllAsync(movies, 300);
        Mover.DeferredDeletesPaused = true; // the archive just wrote LTS: the disk counts as awake, and this test watches the queue
        var rows = new List<StorageTier>();
        foreach (var m in movies.Take(2))
        {
            rows.Add(await _f.Services.GetRequiredService<ArchiveService>().ArchiveFileAsync(new ArchiveFileRequest(m.Path, Path.GetDirectoryName(Path.GetDirectoryName(m.Path))!, [m.Item.Id]), CancellationToken.None));
        }

        Assert.All(rows, r => Assert.True(File.Exists(r.LtsPath)));
        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 1);
        _f.Log.Reset();
        _f.Grab.Reset();
        using var atime = new AtimeWatch(rows.Select(r => r.LtsPath).ToArray(), _f.Lts);

        // planning and announcing read no LTS file
        var preview = await Prune.PreviewAsync(CancellationToken.None);
        Assert.Equal("lts", preview.Plan.WouldAnnounce.Single(u => u.ItemId == movies[0].Item.Id).Tier);
        await Prune.RunAsync(false, CancellationToken.None);
        Assert.Equal(3, (await Notices.PendingAsync(CancellationToken.None)).Count);
        Assert.Empty(_f.Log.LtsHits);
        atime.AssertUntouched();

        // the day: the archived titles' files are queued for deletion, once, in the queue the mover runs in a batch
        var day = await Prune.RunAsync(false, CancellationToken.None, DateTime.UtcNow.AddDays(8));
        Assert.Equal(3, day.Pruned);
        Assert.Empty(_f.Log.LtsHits);
        atime.AssertUntouched();
        var queue = await Inventory.GetPendingLtsDeletesAsync(CancellationToken.None);
        Assert.All(rows, r => Assert.Contains(queue, q => q.LtsPath == r.LtsPath && q.Reason == "pruned"));
        Assert.All(rows, r => Assert.True(File.Exists(r.LtsPath), "the disk is not woken for each title"));
        Assert.All(rows, r => Assert.Null(Inventory.GetByFile(r.FileId)));
        Assert.False(File.Exists(movies[2].Path));
        Assert.DoesNotContain("prune-unmonitor", _f.Grab.Calls); // archived: jellyboost-grab was told when it was archived, nothing to ask again
        Assert.Contains("prune-delete", _f.Grab.Calls); // the title still on STS
        Assert.All(movies, m => Assert.Null(Library.GetItemById(m.Item.Id)));

        // the mover deletes the batch when the disk is awake anyway
        Mover.DeferredDeletesPaused = false;
        _f.Services.GetRequiredService<FileReaderRegistry>().NoteLtsActivity();
        var deleted = await Mover.RunDeferredDeletesAsync(CancellationToken.None);
        Assert.True(deleted >= 2);
        Assert.All(rows, r => Assert.False(File.Exists(r.LtsPath)));
    }

    // ---------------------------------------------------------------- guards

    [Fact]
    public async Task Guard_AnUnmountedLibraryRoot_MeansNoPruning()
    {
        var movies = await MakeMoviesAsync("pr-mv-guard-a", ["G1 (2001)", "G2 (2002)"]);
        await AgeAllAsync(movies, 300);
        var emptied = await MakeMoviesAsync("pr-mv-guard-b", ["Gone (2003)"]);
        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 1);
        try
        {
            // the disk behind the second library disappears and leaves an empty mount point
            Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(emptied[0].Path))!, true);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetDirectoryName(emptied[0].Path))!);

            var run = await Prune.RunAsync(false, CancellationToken.None);

            Assert.Equal("library-unavailable", run.Blocked);
            Assert.Equal(0, run.Announced);
            Assert.Equal("library-unavailable", (await Prune.PreviewAsync(CancellationToken.None)).Blocked);
            Assert.Empty(await Notices.PendingAsync(CancellationToken.None));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(emptied[0].Path))!, true); // removed with the library in DisposeAsync
        }
    }

    // ---------------------------------------------------------------- API

    [Fact]
    public async Task Api_NoticesKeepUndo_Rights_AndAdminEndpoints()
    {
        var movies = await MakeMoviesAsync("pr-mv-api", ["Api1 (2001)", "Api2 (2002)", "Api3 (2003)", "Api4 (2004)"]);
        for (var i = 0; i < movies.Count; i++)
        {
            await AgeAsync(movies[i].Item, 400 - (i * 10));
        }

        SetConfig(c => c.Enabled = true);
        SetSpace(stsFree: 99_500, ltsFree: 99_500);
        var admin = await CamelClientAsync();
        var adminId = await UserIdAsync(admin);
        using (var created = await admin.PostAsJsonAsync("/Users/New", new { Name = "prune-viewer", Password = "viewer-pw-1" }))
        {
            Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        }

        using var viewer = await LoginAsync("prune-viewer", "viewer-pw-1");
        var discover = _f.Services.GetRequiredService<IServerConfigurationManager>().GetConfiguration<JellyboostDiscoverConfiguration>(JellyboostDiscoverConfiguration.Key);
        var before = discover.RequestUsers.ToList();
        try
        {
            // admin-only endpoints
            using (var denied = await viewer.GetAsync("/Jellyboost/Prune/Preview"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }

            using (var denied = await viewer.PostAsync("/Jellyboost/Prune/Run", null))
            {
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }

            using (var denied = await viewer.GetAsync("/Jellyboost/Prune/Log"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }

            using (var anonymous = _f.CreateClient())
            using (var unauthorized = await anonymous.GetAsync("/Jellyboost/Prune/Notices"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            }

            // the preview, then a run
            var preview = await GetJsonAsync(admin, "/Jellyboost/Prune/Preview");
            Assert.True(preview.GetProperty("enabled").GetBoolean());
            Assert.True(preview.GetProperty("active").GetBoolean());
            Assert.Equal(2, preview.GetProperty("wouldAnnounce").GetArrayLength());
            Assert.Equal(10, preview.GetProperty("lowPercent").GetInt32());
            Assert.Equal(2_000_000, preview.GetProperty("space").GetProperty("totalBytes").GetInt64());
            using var run = await admin.PostAsync("/Jellyboost/Prune/Run", null);
            var runJson = JsonDocument.Parse(await run.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(2, runJson.GetProperty("announced").GetInt32());

            // everyone sees the notices of what they can see; the shape is what the apps read
            var notices = await GetJsonAsync(viewer, "/Jellyboost/Prune/Notices");
            Assert.Equal(2, notices.GetProperty("notices").GetArrayLength());
            var n0 = notices.GetProperty("notices")[0];
            Assert.Equal("movie", n0.GetProperty("kind").GetString());
            Assert.Equal(movies[0].Item.Id, n0.GetProperty("itemId").GetString().ToGuid());
            Assert.Equal("pending", n0.GetProperty("state").GetString());
            Assert.Equal(7, n0.GetProperty("daysLeft").GetInt32());
            Assert.True(n0.GetProperty("bytes").GetInt64() > 0);
            Assert.True(n0.TryGetProperty("pruneAt", out _));
            Assert.True(n0.TryGetProperty("announcedAt", out _));
            var noticeId = n0.GetProperty("id").GetString().ToGuid();

            // only the admin is a requester: the viewer sees the countdown but cannot keep
            discover.RequestUsers = [adminId.ToString("N")];
            Assert.False((await GetJsonAsync(viewer, "/Jellyboost/Prune/Notices")).GetProperty("canKeep").GetBoolean());
            Assert.False((await GetJsonAsync(viewer, "/Jellyboost/Prune/Notices")).GetProperty("notices")[0].GetProperty("canKeep").GetBoolean());
            using (var forbidden = await viewer.PostAsync($"/Jellyboost/Prune/Notices/{noticeId}/Keep", null))
            {
                Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            }

            using (var forbidden = await viewer.DeleteAsync($"/Jellyboost/Prune/Notices/{noticeId}/Keep"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            }

            Assert.Equal(PruneNotice.Pending, (await Notices.GetAsync(noticeId, CancellationToken.None))!.State);

            // the admin keeps it: a replacement is announced, with its own countdown
            Assert.True((await GetJsonAsync(admin, "/Jellyboost/Prune/Notices")).GetProperty("notices")[0].GetProperty("canKeep").GetBoolean());
            using var kept = await admin.PostAsync($"/Jellyboost/Prune/Notices/{noticeId}/Keep", null);
            var keptJson = JsonDocument.Parse(await kept.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
            Assert.Equal("kept", keptJson.GetProperty("kept").GetProperty("state").GetString());
            Assert.Equal(1, keptJson.GetProperty("replacements").GetArrayLength());
            Assert.Equal(7, keptJson.GetProperty("replacements")[0].GetProperty("daysLeft").GetInt32());

            // a requester may keep too; unknown notices are 404
            discover.RequestUsers = [];
            var next = (await GetJsonAsync(viewer, "/Jellyboost/Prune/Notices")).GetProperty("notices")[0].GetProperty("id").GetString().ToGuid();
            using (var ok = await viewer.PostAsync($"/Jellyboost/Prune/Notices/{next}/Keep", null))
            {
                Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            }

            using (var missing = await viewer.PostAsync($"/Jellyboost/Prune/Notices/{Guid.NewGuid()}/Keep", null))
            {
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            }

            // undo the admin's keep
            using (var undo = await admin.DeleteAsync($"/Jellyboost/Prune/Notices/{noticeId}/Keep"))
            {
                Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
                Assert.Equal("pending", JsonDocument.Parse(await undo.Content.ReadAsStringAsync()).RootElement.GetProperty("state").GetString());
            }

            using (var again = await admin.DeleteAsync($"/Jellyboost/Prune/Notices/{noticeId}/Keep"))
            {
                Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            }

            var log = JsonDocument.Parse(await admin.GetStringAsync("/Jellyboost/Prune/Log")).RootElement;
            Assert.True(log.GetArrayLength() >= 3);
            Assert.Contains(log.EnumerateArray(), e => e.GetProperty("state").GetString() == "kept" && e.GetProperty("resolvedByName").GetString() == "prune-viewer");
        }
        finally
        {
            discover.RequestUsers = before;
        }
    }

    [Fact]
    public async Task Visibility_NoticesOnlyForTitlesTheUserCanSee()
    {
        var movies = await MakeMoviesAsync("pr-mv-vis", ["Vis1 (2001)", "Vis2 (2002)"]);
        await AgeAllAsync(movies, 300);
        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 1);
        await Prune.RunAsync(false, CancellationToken.None);
        var all = await Notices.PendingAsync(CancellationToken.None);
        Assert.NotEmpty(all);
        var admin = await ClientAsync();
        using (var created = await admin.PostAsJsonAsync("/Users/New", new { Name = "prune-limited", Password = "limited-pw-1" }))
        {
            Assert.True(created.IsSuccessStatusCode);
        }

        var limited = Users.GetUserByName("prune-limited")!;
        Assert.Equal(all.Count, (await Prune.GetVisibleNoticesAsync(limited.Id, CancellationToken.None)).Count);

        // library access taken away
        limited.SetPermission(PermissionKind.EnableAllFolders, false);
        limited.SetPreference(PreferenceKind.EnabledFolders, Array.Empty<Guid>());
        await Users.UpdateUserAsync(limited);
        Assert.Empty(await Prune.GetVisibleNoticesAsync(limited.Id, CancellationToken.None));

        // access to the library but a parental rating that is too high
        limited.SetPermission(PermissionKind.EnableAllFolders, true);
        limited.MaxParentalRatingScore = 1;
        await Users.UpdateUserAsync(limited);
        foreach (var m in movies)
        {
            m.Item.OfficialRating = "R";
            await m.Item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        }

        Assert.Empty(await Prune.GetVisibleNoticesAsync(limited.Id, CancellationToken.None));
        limited.MaxParentalRatingScore = null;
        await Users.UpdateUserAsync(limited);
        Assert.Equal(all.Count, (await Prune.GetVisibleNoticesAsync(limited.Id, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Api_KeepAndKeepForever_ReplacementsOnlyCarryTitlesTheUserCanSee()
    {
        var visible = await MakeMoviesAsync("pr-mv-leak-a", ["LeakA (2001)"]);
        var hidden = await MakeMoviesAsync("pr-mv-leak-b", ["LeakB1 (2002)", "LeakB2 (2003)", "LeakB3 (2004)", "LeakB4 (2005)", "LeakB5 (2006)", "LeakB6 (2007)"]);
        await AgeAsync(visible[0].Item, 400); // the oldest: announced first
        for (var i = 0; i < hidden.Count; i++)
        {
            await AgeAsync(hidden[i].Item, 390 - (i * 10));
        }

        var hiddenIds = hidden.Select(m => m.Item.Id).ToHashSet();
        SetConfig(c => c.Enabled = true);
        SetSpace(stsFree: 90_000, ltsFree: 90_000); // 120 KB short: three titles, and two of them are not enough once one is kept
        await Prune.RunAsync(false, CancellationToken.None);
        var admin = await CamelClientAsync();
        using var limited = await NewUserAsync(admin, "prune-leak-user");
        var before = AllMayKeep();
        try
        {
            await RestrictAsync("prune-leak-user", FolderOf(visible[0].Item));
            var own = Assert.Single((await GetJsonAsync(limited, "/Jellyboost/Prune/Notices")).GetProperty("notices").EnumerateArray());
            var noticeId = own.GetProperty("id").GetString().ToGuid();
            Assert.Equal(visible[0].Item.Id, own.GetProperty("itemId").GetString().ToGuid());

            // the restricted user keeps it: a replacement is announced in the library they cannot see, and they are not told of it
            var (status, kept) = await PostJsonAsync(limited, $"/Jellyboost/Prune/Notices/{noticeId}/Keep");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.False(kept.GetProperty("alreadyKept").GetBoolean());
            Assert.True(kept.GetProperty("kept").GetProperty("resolvedByYou").GetBoolean());
            Assert.Equal(0, kept.GetProperty("replacements").GetArrayLength());
            var announced = (await Notices.PendingAsync(CancellationToken.None)).Where(n => n.ReplacesNoticeId == noticeId).ToList();
            Assert.NotEmpty(announced);
            Assert.All(announced, n => Assert.Contains(n.ItemId, hiddenIds));

            // undone by the same user; an administrator who keeps it is told of the replacement
            using (var undo = await limited.DeleteAsync($"/Jellyboost/Prune/Notices/{noticeId}/Keep"))
            {
                Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
            }

            var (adminStatus, adminKept) = await PostJsonAsync(admin, $"/Jellyboost/Prune/Notices/{noticeId}/Keep");
            Assert.Equal(HttpStatusCode.OK, adminStatus);
            Assert.NotEqual(0, adminKept.GetProperty("replacements").GetArrayLength());
            Assert.All(adminKept.GetProperty("replacements").EnumerateArray(), r => Assert.Contains(r.GetProperty("itemId").GetString().ToGuid(), hiddenIds));
            using (var undo = await admin.DeleteAsync($"/Jellyboost/Prune/Notices/{noticeId}/Keep"))
            {
                Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
            }

            // keep forever: the same rule for the notices that take the place of the withdrawn one
            var (kfStatus, kf) = await PostJsonAsync(limited, $"/Jellyboost/Prune/KeepForever/{visible[0].Item.Id}");
            Assert.Equal(HttpStatusCode.OK, kfStatus);
            Assert.True(kf.GetProperty("kept").GetBoolean());
            Assert.Equal(0, kf.GetProperty("replacements").GetArrayLength());
            Assert.Contains(await Notices.PendingAsync(CancellationToken.None), n => n.ReplacesNoticeId == noticeId && hiddenIds.Contains(n.ItemId));

            var target = (await Notices.PendingAsync(CancellationToken.None)).First(n => hiddenIds.Contains(n.ItemId));
            var (adminKfStatus, adminKf) = await PostJsonAsync(admin, $"/Jellyboost/Prune/KeepForever/{target.ItemId}");
            Assert.Equal(HttpStatusCode.OK, adminKfStatus);
            Assert.NotEqual(0, adminKf.GetProperty("replacements").GetArrayLength());
            Assert.All(adminKf.GetProperty("replacements").EnumerateArray(), r => Assert.Contains(r.GetProperty("itemId").GetString().ToGuid(), hiddenIds));
        }
        finally
        {
            RestoreMayKeep(before);
        }
    }

    [Fact]
    public async Task Api_UndoKeep_OnlyByTheKeeperOrAnAdministrator_AndASecondKeepReportsAlreadyKept()
    {
        var movies = await MakeMoviesAsync("pr-mv-owner", ["Own1 (2001)", "Own2 (2002)", "Own3 (2003)", "Own4 (2004)"]);
        for (var i = 0; i < movies.Count; i++)
        {
            await AgeAsync(movies[i].Item, 400 - (i * 10));
        }

        SetConfig(c => c.Enabled = true);
        SetSpace(stsFree: 99_500, ltsFree: 99_500);
        await Prune.RunAsync(false, CancellationToken.None);
        var admin = await CamelClientAsync();
        using var a = await NewUserAsync(admin, "prune-keeper-a");
        using var b = await NewUserAsync(admin, "prune-keeper-b");
        var aId = Users.GetUserByName("prune-keeper-a")!.Id;
        var before = AllMayKeep();
        try
        {
            var noticeId = (await Notices.PendingAsync(CancellationToken.None)).Single(n => n.ItemId == movies[0].Item.Id).Id;
            var url = $"/Jellyboost/Prune/Notices/{noticeId}/Keep";

            // A keeps it
            var (status, first) = await PostJsonAsync(a, url);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.False(first.GetProperty("alreadyKept").GetBoolean());
            Assert.True(first.GetProperty("kept").GetProperty("resolvedByYou").GetBoolean());
            Assert.Equal(1, first.GetProperty("replacements").GetArrayLength());

            // B keeps it too: already kept, nothing changes, the notice still names A
            var (status2, second) = await PostJsonAsync(b, url);
            Assert.Equal(HttpStatusCode.OK, status2);
            Assert.True(second.GetProperty("alreadyKept").GetBoolean());
            Assert.False(second.GetProperty("kept").GetProperty("resolvedByYou").GetBoolean());
            Assert.Equal("kept", second.GetProperty("kept").GetProperty("state").GetString());
            Assert.Equal(first.GetProperty("kept").GetProperty("resolvedAt").GetDateTime(), second.GetProperty("kept").GetProperty("resolvedAt").GetDateTime());
            Assert.Equal(0, second.GetProperty("replacements").GetArrayLength());
            var stored = (await Notices.GetAsync(noticeId, CancellationToken.None))!;
            Assert.Equal(aId, stored.ResolvedBy);
            Assert.Equal("prune-keeper-a", stored.ResolvedByName);

            // B may not undo A's keep
            using (var refused = await b.DeleteAsync(url))
            {
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                Assert.Contains("This title was not kept recently.", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            Assert.Equal(PruneNotice.Kept, (await Notices.GetAsync(noticeId, CancellationToken.None))!.State);

            // A may
            using (var undone = await a.DeleteAsync(url))
            {
                Assert.Equal(HttpStatusCode.OK, undone.StatusCode);
                Assert.Equal("pending", JsonDocument.Parse(await undone.Content.ReadAsStringAsync()).RootElement.GetProperty("state").GetString());
            }

            // an administrator may undo anyone's keep
            Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync(a, url)).Status);
            using (var undone = await admin.DeleteAsync(url))
            {
                Assert.Equal(HttpStatusCode.OK, undone.StatusCode);
                Assert.Equal("pending", JsonDocument.Parse(await undone.Content.ReadAsStringAsync()).RootElement.GetProperty("state").GetString());
            }

            // a user who cannot see the title gets 404, as Keep answers
            Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync(a, url)).Status);
            await RestrictAsync("prune-keeper-b");
            using (var hidden = await b.DeleteAsync(url))
            {
                Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            }

            Assert.Equal(HttpStatusCode.NotFound, (await PostJsonAsync(b, url)).Status);
            using (var unknown = await a.DeleteAsync($"/Jellyboost/Prune/Notices/{Guid.NewGuid()}/Keep"))
            {
                Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            }

            Assert.Equal(PruneNotice.Kept, (await Notices.GetAsync(noticeId, CancellationToken.None))!.State);
        }
        finally
        {
            RestoreMayKeep(before);
        }
    }

    [Fact]
    public async Task Api_Keep_AfterKeepForeverWithdrewTheNotice_ConflictForAnyoneWhoCanSeeIt_NotFoundOtherwise()
    {
        var movies = await MakeMoviesAsync("pr-mv-gone", ["Gone1 (2001)", "Gone2 (2002)", "Gone3 (2003)", "Gone4 (2004)"]);
        for (var i = 0; i < movies.Count; i++)
        {
            await AgeAsync(movies[i].Item, 400 - (i * 10));
        }

        SetConfig(c => c.Enabled = true);
        SetSpace(stsFree: 99_500, ltsFree: 99_500);
        await Prune.RunAsync(false, CancellationToken.None);
        var admin = await CamelClientAsync();
        using var seer = await NewUserAsync(admin, "prune-gone-seer");
        using var blind = await NewUserAsync(admin, "prune-gone-blind");
        var before = AllMayKeep();
        try
        {
            await RestrictAsync("prune-gone-blind");
            var noticeId = (await Notices.PendingAsync(CancellationToken.None)).Single(n => n.ItemId == movies[0].Item.Id).Id;
            Assert.Equal("set", (await Prune.SetKeepForeverAsync(movies[0].Item.Id, Admin.Id, CancellationToken.None)).Outcome);
            Assert.Equal(PruneNotice.CancelledBySystem, (await Notices.GetAsync(noticeId, CancellationToken.None))!.State);
            var url = $"/Jellyboost/Prune/Notices/{noticeId}/Keep";

            using (var conflict = await admin.PostAsync(url, null))
            {
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            }

            using (var conflict = await seer.PostAsync(url, null))
            {
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                Assert.Contains("The title is no longer leaving.", await conflict.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            using (var notVisible = await blind.PostAsync(url, null))
            {
                Assert.Equal(HttpStatusCode.NotFound, notVisible.StatusCode);
            }

            using (var missing = await seer.PostAsync($"/Jellyboost/Prune/Notices/{Guid.NewGuid()}/Keep", null))
            {
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            }
        }
        finally
        {
            RestoreMayKeep(before);
        }
    }

    [Fact]
    public async Task Seasons_AreAnnouncedAndPruned_NewestSeasonLast()
    {
        var shows = await MakeSeriesAsync("pr-tv-prune", [("Prune Show", [2, 2])], 60_000); // a season is 120 KB
        foreach (var e in shows[0].Episodes)
        {
            await AgeAsync(e, e.ParentIndexNumber == 1 ? 400 : 300);
        }

        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 9); // 18 KB short... of 120 KB: one season is enough
        await Prune.RunAsync(false, CancellationToken.None);
        var pending = await Notices.PendingAsync(CancellationToken.None);
        var notice = Assert.Single(pending);
        Assert.Equal("season", notice.Kind);
        Assert.Equal(shows[0].Seasons[0], notice.ItemId);
        Assert.Equal(shows[0].SeriesId, notice.SeriesId);

        var day = await Prune.RunAsync(false, CancellationToken.None, DateTime.UtcNow.AddDays(8));

        Assert.Equal(1, day.Pruned);
        Assert.All(shows[0].Episodes.Where(e => e.ParentIndexNumber == 1), e => Assert.False(File.Exists(e.Path)));
        Assert.All(shows[0].Episodes.Where(e => e.ParentIndexNumber == 2), e => Assert.True(File.Exists(e.Path)));
        Assert.Null(Library.GetItemById(shows[0].Episodes.First(e => e.ParentIndexNumber == 1).Id));
        Assert.NotNull(Library.GetItemById(shows[0].Episodes.First(e => e.ParentIndexNumber == 2).Id));
    }

    // ---------------------------------------------------------------- keep forever

    [Fact]
    public async Task KeepForever_Movie_IsNeverAnnounced_UnsetRestoresIt_AndArchivingIsNotAffected()
    {
        var movies = await MakeMoviesAsync("pr-mv-kf", ["Kf1 (2001)", "Kf2 (2002)", "Kf3 (2003)", "Kf4 (2004)"]);
        for (var i = 0; i < movies.Count; i++)
        {
            await AgeAsync(movies[i].Item, 400 - (i * 10));
        }

        SetConfig(c => c.Enabled = true);
        SetSpace(stsFree: 99_500, ltsFree: 99_500); // two titles must go
        var set = await Prune.SetKeepForeverAsync(movies[0].Item.Id, Admin.Id, CancellationToken.None);
        Assert.Equal("set", set.Outcome);
        Assert.Equal("movie", set.State!.Kind);
        Assert.Equal("already", (await Prune.SetKeepForeverAsync(movies[0].Item.Id, Admin.Id, CancellationToken.None)).Outcome);

        await Prune.RunAsync(false, CancellationToken.None);

        var pending = await Notices.PendingAsync(CancellationToken.None);
        Assert.Equal([movies[1].Item.Id, movies[2].Item.Id], pending.Select(n => n.ItemId).OrderBy(id => movies.FindIndex(m => m.Item.Id == id)));
        var preview = await Prune.PreviewAsync(CancellationToken.None);
        var excluded = preview.Excluded.Single(u => u.ItemId == movies[0].Item.Id);
        Assert.Equal("kept-forever", excluded.Reason);
        Assert.Equal(Admin.Username, excluded.Detail);

        // pruning day: even a (stale) notice for it would be withdrawn, never executed
        var stale = new PruneNotice { Id = Guid.NewGuid(), Kind = "movie", ItemId = movies[0].Item.Id, Title = "Kf1", Bytes = 50_000, AnnouncedAt = DateTime.UtcNow.AddDays(-8), PruneAt = DateTime.UtcNow.AddDays(-1), State = PruneNotice.Pending };
        await Notices.AddAsync([stale], CancellationToken.None);
        await Prune.RunAsync(false, CancellationToken.None);
        Assert.True(File.Exists(movies[0].Path));
        var staleNow = await Notices.GetAsync(stale.Id, CancellationToken.None);
        Assert.Equal("kept-forever", staleNow!.Reason);

        // archiving still sees it: only deletion is prevented
        var policy = await ArchivePolicyService.EvaluateAsync(new ArchivePolicySettings(true, 90, 60, "all", 20), DateTime.UtcNow, CancellationToken.None);
        Assert.Contains(policy.Candidates, c => c.ItemId.Equals(movies[0].Item.Id));

        // released: it is a candidate again, and the history remembers
        var removed = await Prune.RemoveKeepForeverAsync(movies[0].Item.Id, Admin.Id, CancellationToken.None);
        Assert.Equal("removed", removed.Outcome);
        Assert.Equal("not-kept", (await Prune.RemoveKeepForeverAsync(movies[0].Item.Id, Admin.Id, CancellationToken.None)).Outcome);
        Assert.Contains((await Prune.PreviewAsync(CancellationToken.None)).NextInLine, u => u.ItemId == movies[0].Item.Id);
        var history = Assert.Single(await Prune.GetKeepForeverAsync(CancellationToken.None));
        Assert.Equal(Admin.Username, history.RemovedByName);
        Assert.NotNull(history.RemovedAt);
    }

    [Fact]
    public async Task KeepForever_Series_CoversEverySeason_EvenOneAddedLater()
    {
        var shows = await MakeSeriesAsync("pr-tv-kf", [("Forever Show", [2]), ("Other Show", [2])], 60_000);
        foreach (var e in shows[0].Episodes)
        {
            await AgeAsync(e, 400);
        }

        foreach (var e in shows[1].Episodes)
        {
            await AgeAsync(e, 300);
        }

        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 9); // one season is enough
        Assert.Equal("set", (await Prune.SetKeepForeverAsync(shows[0].SeriesId, Admin.Id, CancellationToken.None)).Outcome);

        // a season that shows up afterwards is covered too
        var folder = Path.GetDirectoryName(Path.GetDirectoryName(shows[0].Episodes[0].Path))!;
        var lateFile = Path.Combine(folder, "Season 02", "Forever Show S02E01.mkv");
        Fake(lateFile, 60_000);
        await ScanAsync();
        var late = Assert.IsType<Episode>(Library.FindByPath(lateFile, false));
        await SeedStreamsAsync(late);
        await AgeAsync(late, 500);

        await Prune.RunAsync(false, CancellationToken.None);

        var notice = Assert.Single(await Notices.PendingAsync(CancellationToken.None));
        Assert.Equal(shows[1].Seasons[0], notice.ItemId); // the other show goes, though it is younger
        var preview = await Prune.PreviewAsync(CancellationToken.None);
        Assert.Equal("kept-forever", preview.Excluded.Single(u => u.ItemId == shows[0].Seasons[0]).Reason);
        Assert.Equal("kept-forever", preview.Excluded.Single(u => u.ItemId == late.SeasonId).Reason);
        Assert.DoesNotContain(preview.NextInLine, u => u.SeriesId == shows[0].SeriesId);

        // an episode answers for its season; a season of a kept series cannot be released alone
        var state = await Prune.GetKeepForeverStateAsync(shows[0].Episodes[0].Id, CancellationToken.None);
        Assert.True(state!.Kept);
        Assert.True(state.Inherited);
        Assert.Equal("inherited", (await Prune.RemoveKeepForeverAsync(shows[0].Seasons[0], Admin.Id, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task KeepForever_Season_ProtectsOnlyThatSeason()
    {
        var shows = await MakeSeriesAsync("pr-tv-kfs", [("Season Show", [2, 2])], 60_000);
        foreach (var e in shows[0].Episodes)
        {
            await AgeAsync(e, e.ParentIndexNumber == 1 ? 400 : 300);
        }

        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 9);
        await Prune.SetKeepForeverAsync(shows[0].Seasons[0], Admin.Id, CancellationToken.None);

        await Prune.RunAsync(false, CancellationToken.None);

        var notice = Assert.Single(await Notices.PendingAsync(CancellationToken.None));
        Assert.Equal(shows[0].Seasons[1], notice.ItemId); // season 2 goes, though season 1 is older
        Assert.False((await Prune.GetKeepForeverStateAsync(shows[0].Seasons[1], CancellationToken.None))!.Kept);
        Assert.False((await Prune.GetKeepForeverStateAsync(shows[0].SeriesId, CancellationToken.None))!.Kept);
    }

    [Fact]
    public async Task KeepForever_OnAnAnnouncedTitle_WithdrawsTheNotice_AndTheNextOneTakesItsPlace()
    {
        var movies = await MakeMoviesAsync("pr-mv-kfa", ["Ka1 (2001)", "Ka2 (2002)", "Ka3 (2003)", "Ka4 (2004)"]);
        for (var i = 0; i < movies.Count; i++)
        {
            await AgeAsync(movies[i].Item, 400 - (i * 10));
        }

        SetConfig(c => c.Enabled = true);
        SetSpace(stsFree: 99_500, ltsFree: 99_500);
        await Prune.RunAsync(false, CancellationToken.None);
        var first = (await Notices.PendingAsync(CancellationToken.None)).Single(n => n.ItemId == movies[0].Item.Id);

        var result = await Prune.SetKeepForeverAsync(movies[0].Item.Id, Admin.Id, CancellationToken.None);

        var replacement = Assert.Single(result.Replacements);
        Assert.Equal(movies[2].Item.Id, replacement.ItemId);
        Assert.Equal(first.Id, replacement.ReplacesNoticeId);
        Assert.True((replacement.PruneAt - DateTime.UtcNow).TotalDays is > 6.99 and < 7.01, "a full countdown");
        var withdrawn = (await Notices.GetAsync(first.Id, CancellationToken.None))!;
        Assert.Equal(PruneNotice.CancelledBySystem, withdrawn.State);
        Assert.Equal("kept-forever", withdrawn.Reason);
        Assert.Equal(Admin.Username, withdrawn.ResolvedByName);
        var pending = await Notices.PendingAsync(CancellationToken.None);
        Assert.Equal(2, pending.Count);
        Assert.DoesNotContain(pending, n => n.ItemId == movies[0].Item.Id);
    }

    [Fact]
    public async Task KeepForever_Api_StateRights_AndAdminList()
    {
        var movies = await MakeMoviesAsync("pr-mv-kfapi", ["Kapi1 (2001)", "Kapi2 (2002)"]);
        var shows = await MakeSeriesAsync("pr-tv-kfapi", [("Api Show", [1])], 60_000);
        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 50);
        var admin = await CamelClientAsync();
        var adminId = await UserIdAsync(admin);
        using (var created = await admin.PostAsJsonAsync("/Users/New", new { Name = "keep-viewer", Password = "viewer-pw-2" }))
        {
            Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        }

        using var viewer = await LoginAsync("keep-viewer", "viewer-pw-2");
        var discover = _f.Services.GetRequiredService<IServerConfigurationManager>().GetConfiguration<JellyboostDiscoverConfiguration>(JellyboostDiscoverConfiguration.Key);
        var before = discover.RequestUsers.ToList();
        try
        {
            discover.RequestUsers = [adminId.ToString("N")]; // the viewer may not
            var movieId = movies[0].Item.Id;
            var seen = await GetJsonAsync(viewer, $"/Jellyboost/Prune/KeepForever/{movieId}");
            Assert.False(seen.GetProperty("kept").GetBoolean());
            Assert.False(seen.GetProperty("canChange").GetBoolean());
            Assert.True(seen.GetProperty("enabled").GetBoolean());
            Assert.Equal("movie", seen.GetProperty("kind").GetString());
            using (var denied = await viewer.PostAsync($"/Jellyboost/Prune/KeepForever/{movieId}", null))
            {
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }

            using (var denied = await viewer.DeleteAsync($"/Jellyboost/Prune/KeepForever/{movieId}"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }

            using (var denied = await viewer.GetAsync("/Jellyboost/Prune/KeepForever"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }

            using (var anonymous = _f.CreateClient())
            using (var unauthorized = await anonymous.GetAsync($"/Jellyboost/Prune/KeepForever/{movieId}"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            }

            using (var unknown = await admin.GetAsync($"/Jellyboost/Prune/KeepForever/{Guid.NewGuid()}"))
            {
                Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            }

            // the admin keeps the movie and the series
            using (var ok = await admin.PostAsync($"/Jellyboost/Prune/KeepForever/{movieId}", null))
            {
                Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
                var json = JsonDocument.Parse(await ok.Content.ReadAsStringAsync()).RootElement;
                Assert.True(json.GetProperty("kept").GetBoolean());
                Assert.Equal(Admin.Username, json.GetProperty("keptByName").GetString());
            }

            using (var ok = await admin.PostAsync($"/Jellyboost/Prune/KeepForever/{shows[0].SeriesId}", null))
            {
                Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            }

            // everybody sees it; an episode answers for its season, kept through the series
            Assert.True((await GetJsonAsync(viewer, $"/Jellyboost/Prune/KeepForever/{movieId}")).GetProperty("kept").GetBoolean());
            var episode = await GetJsonAsync(viewer, $"/Jellyboost/Prune/KeepForever/{shows[0].Episodes[0].Id}");
            Assert.Equal("season", episode.GetProperty("kind").GetString());
            Assert.Equal(shows[0].Seasons[0], episode.GetProperty("itemId").GetString().ToGuid());
            Assert.True(episode.GetProperty("kept").GetBoolean());
            Assert.True(episode.GetProperty("inherited").GetBoolean());
            using (var conflict = await admin.DeleteAsync($"/Jellyboost/Prune/KeepForever/{shows[0].Seasons[0]}"))
            {
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            }

            // a requester may change it too
            discover.RequestUsers = [];
            using (var ok = await viewer.DeleteAsync($"/Jellyboost/Prune/KeepForever/{shows[0].SeriesId}"))
            {
                Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            }

            Assert.False((await GetJsonAsync(admin, $"/Jellyboost/Prune/KeepForever/{shows[0].Seasons[0]}")).GetProperty("kept").GetBoolean());

            // the administrators' list: kept now, and released with who and when
            var list = JsonDocument.Parse(await admin.GetStringAsync("/Jellyboost/Prune/KeepForever")).RootElement;
            Assert.Equal(2, list.GetArrayLength());
            var live = list.EnumerateArray().Single(e => e.GetProperty("active").GetBoolean());
            Assert.Equal(movieId, live.GetProperty("itemId").GetString().ToGuid());
            Assert.Equal(Admin.Username, live.GetProperty("keptByName").GetString());
            var gone = list.EnumerateArray().Single(e => !e.GetProperty("active").GetBoolean());
            Assert.Equal("keep-viewer", gone.GetProperty("removedByName").GetString());
            Assert.True(gone.TryGetProperty("removedAt", out _));
        }
        finally
        {
            discover.RequestUsers = before;
        }
    }

    [Fact]
    public async Task KeepForever_Api_AlreadyKept_KeptByYou_AndAnyoneWhoMayKeepReleasesAnothersFlag()
    {
        var movies = await MakeMoviesAsync("pr-mv-kfown", ["Kown1 (2001)", "Kown2 (2002)"]);
        SetConfig(c => c.Enabled = true);
        SetSpace(freePercent: 50);
        var admin = await CamelClientAsync();
        using var a = await NewUserAsync(admin, "keep-owner-a");
        using var b = await NewUserAsync(admin, "keep-owner-b");
        var before = AllMayKeep();
        try
        {
            var url = $"/Jellyboost/Prune/KeepForever/{movies[0].Item.Id}";
            var (status, set) = await PostJsonAsync(a, url);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.True(set.GetProperty("kept").GetBoolean());
            Assert.False(set.GetProperty("alreadyKept").GetBoolean());
            Assert.True(set.GetProperty("keptByYou").GetBoolean());

            // B sets it too: already kept, by A
            var (status2, again) = await PostJsonAsync(b, url);
            Assert.Equal(HttpStatusCode.OK, status2);
            Assert.True(again.GetProperty("alreadyKept").GetBoolean());
            Assert.False(again.GetProperty("keptByYou").GetBoolean());
            Assert.Equal("keep-owner-a", again.GetProperty("keptByName").GetString());
            Assert.Equal(set.GetProperty("keptAt").GetDateTime(), again.GetProperty("keptAt").GetDateTime());

            // reads carry who kept it, never alreadyKept
            var read = await GetJsonAsync(a, url);
            Assert.True(read.GetProperty("keptByYou").GetBoolean());
            Assert.False(read.GetProperty("alreadyKept").GetBoolean());

            // the rule as it stands: anyone who may keep titles and can see this one releases it, whoever kept it
            using (var released = await b.DeleteAsync(url))
            {
                Assert.Equal(HttpStatusCode.OK, released.StatusCode);
                Assert.False(JsonDocument.Parse(await released.Content.ReadAsStringAsync()).RootElement.GetProperty("kept").GetBoolean());
            }

            var history = Assert.Single(await Prune.GetKeepForeverAsync(CancellationToken.None));
            Assert.Equal("keep-owner-a", history.UserName);
            Assert.Equal("keep-owner-b", history.RemovedByName);
        }
        finally
        {
            RestoreMayKeep(before);
        }
    }

    [Fact]
    public async Task KeepForever_Batch_States_Visibility_InheritedSeasons_Rights_UnknownIds_AndCap()
    {
        var movies = await MakeMoviesAsync("pr-mv-kfb", ["Kb1 (2001)", "Kb2 (2002)"]);
        var shows = await MakeSeriesAsync("pr-tv-kfb", [("Batch Show", [1, 1]), ("Loose Show", [1])], 60_000);
        SetConfig(c => c.Enabled = false); // the button stays while pruning is off
        var admin = await CamelClientAsync();
        var adminId = await UserIdAsync(admin);
        using (var created = await admin.PostAsJsonAsync("/Users/New", new { Name = "keep-batch", Password = "viewer-pw-3" }))
        {
            Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        }

        using var viewer = await LoginAsync("keep-batch", "viewer-pw-3");
        viewer.DefaultRequestHeaders.Accept.ParseAdd("application/json; profile=\"CamelCase\"");
        var discover = _f.Services.GetRequiredService<IServerConfigurationManager>().GetConfiguration<JellyboostDiscoverConfiguration>(JellyboostDiscoverConfiguration.Key);
        var before = discover.RequestUsers.ToList();
        try
        {
            discover.RequestUsers = [adminId.ToString("N")]; // the viewer may not change anything
            await Prune.SetKeepForeverAsync(movies[0].Item.Id, Admin.Id, CancellationToken.None);
            await Prune.SetKeepForeverAsync(shows[0].SeriesId, Admin.Id, CancellationToken.None);
            await Prune.SetKeepForeverAsync(shows[1].Seasons[0], Admin.Id, CancellationToken.None);

            var ids = new[]
            {
                movies[0].Item.Id, movies[1].Item.Id, shows[0].SeriesId, shows[0].Seasons[0], shows[0].Seasons[1],
                shows[1].SeriesId, shows[1].Seasons[0], shows[0].Episodes[0].Id, Guid.NewGuid(), movies[0].Item.Id,
            };
            using var response = await viewer.PostAsJsonAsync("/Jellyboost/Prune/KeepForever/States", new { ItemIds = ids });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.False(json.GetProperty("canChange").GetBoolean());
            Assert.False(json.GetProperty("enabled").GetBoolean());
            var kept = json.GetProperty("kept");
            Assert.Equal(7, kept.EnumerateObject().Count()); // the episode and the unknown id are left out, the duplicate counted once

            bool Flag(Guid id, string name) => kept.GetProperty(id.ToString("N")).GetProperty(name).GetBoolean();
            Assert.True(Flag(movies[0].Item.Id, "kept"));
            Assert.False(Flag(movies[0].Item.Id, "inherited"));
            Assert.False(Flag(movies[1].Item.Id, "kept"));
            Assert.True(Flag(shows[0].SeriesId, "kept"));
            Assert.False(Flag(shows[0].SeriesId, "inherited"));
            Assert.True(Flag(shows[0].Seasons[0], "kept")); // through the series
            Assert.True(Flag(shows[0].Seasons[0], "inherited"));
            Assert.True(Flag(shows[0].Seasons[1], "inherited"));
            Assert.False(Flag(shows[1].SeriesId, "kept"));
            Assert.True(Flag(shows[1].Seasons[0], "kept")); // its own flag
            Assert.False(Flag(shows[1].Seasons[0], "inherited"));
            Assert.False(kept.TryGetProperty(shows[0].Episodes[0].Id.ToString("N"), out _));

            // library access taken away: nothing of what they cannot see is reported
            var limited = Users.GetUserByName("keep-batch")!;
            limited.SetPermission(PermissionKind.EnableAllFolders, false);
            limited.SetPreference(PreferenceKind.EnabledFolders, Array.Empty<Guid>());
            await Users.UpdateUserAsync(limited);
            using (var hidden = await viewer.PostAsJsonAsync("/Jellyboost/Prune/KeepForever/States", new { ItemIds = ids }))
            {
                Assert.Empty(JsonDocument.Parse(await hidden.Content.ReadAsStringAsync()).RootElement.GetProperty("kept").EnumerateObject());
            }

            limited.SetPermission(PermissionKind.EnableAllFolders, true);
            await Users.UpdateUserAsync(limited);

            // the people who may change it are told so
            discover.RequestUsers = [];
            using (var requester = await viewer.PostAsJsonAsync("/Jellyboost/Prune/KeepForever/States", new { ItemIds = new[] { movies[1].Item.Id } }))
            {
                Assert.True(JsonDocument.Parse(await requester.Content.ReadAsStringAsync()).RootElement.GetProperty("canChange").GetBoolean());
            }

            // the batch has a cap, and needs a session
            using (var tooMany = await admin.PostAsJsonAsync("/Jellyboost/Prune/KeepForever/States", new { ItemIds = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()).ToArray() }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
            }

            using (var atCap = await admin.PostAsJsonAsync("/Jellyboost/Prune/KeepForever/States", new { ItemIds = Enumerable.Range(0, 500).Select(_ => Guid.NewGuid()).ToArray() }))
            {
                Assert.Equal(HttpStatusCode.OK, atCap.StatusCode);
                Assert.Empty(JsonDocument.Parse(await atCap.Content.ReadAsStringAsync()).RootElement.GetProperty("kept").EnumerateObject());
            }

            using (var anonymous = _f.CreateClient())
            using (var unauthorized = await anonymous.PostAsJsonAsync("/Jellyboost/Prune/KeepForever/States", new { ItemIds = ids }))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            }
        }
        finally
        {
            discover.RequestUsers = before;
        }
    }

    // ---------------------------------------------------------------- helpers

    private async Task<HttpClient> CamelClientAsync()
    {
        var client = await ClientAsync();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json; profile=\"CamelCase\"");
        return client;
    }

    private async Task<HttpClient> NewUserAsync(HttpClient admin, string name)
    {
        using (var created = await admin.PostAsJsonAsync("/Users/New", new { Name = name, Password = name + "-pw" }))
        {
            Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        }

        return await LoginAsync(name, name + "-pw");
    }

    /// <summary>Limits a user to the given libraries (none: no library at all).</summary>
    private async Task RestrictAsync(string name, params Guid[] folders)
    {
        var user = Users.GetUserByName(name)!;
        user.SetPermission(PermissionKind.EnableAllFolders, false);
        user.SetPreference(PreferenceKind.EnabledFolders, folders);
        await Users.UpdateUserAsync(user);
    }

    private Guid FolderOf(BaseItem item) => Library.GetCollectionFolders(item).First().Id;

    private JellyboostDiscoverConfiguration DiscoverConfig
        => _f.Services.GetRequiredService<IServerConfigurationManager>().GetConfiguration<JellyboostDiscoverConfiguration>(JellyboostDiscoverConfiguration.Key);

    /// <summary>Lets everybody request in Discover, hence keep titles; returns what to put back.</summary>
    private List<string> AllMayKeep()
    {
        var before = DiscoverConfig.RequestUsers.ToList();
        DiscoverConfig.RequestUsers = [];
        return before;
    }

    private void RestoreMayKeep(List<string> before) => DiscoverConfig.RequestUsers = before;

    private static async Task<(HttpStatusCode Status, JsonElement Json)> PostJsonAsync(HttpClient client, string url)
    {
        using var response = await client.PostAsync(url, null);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, response.IsSuccessStatusCode ? JsonDocument.Parse(body).RootElement.Clone() : default);
    }

    private async Task<HttpClient> LoginAsync(string name, string password)
    {
        var client = _f.CreateClient();
        using var auth = new HttpRequestMessage(HttpMethod.Post, "/Users/AuthenticateByName") { Content = JsonContent.Create(new { Username = name, Pw = password }) };
        auth.Headers.TryAddWithoutValidation(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader);
        using var response = await client.SendAsync(auth);
        response.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("AccessToken").GetString();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json; profile=\"CamelCase\"");
        client.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader + $", Token=\"{token}\"");
        return client;
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
        => JsonDocument.Parse(await GetAsync(client, url)).RootElement.Clone();

    private void SetConfig(Action<JellyboostPruneConfiguration> change)
    {
        var c = new JellyboostPruneConfiguration();
        change(c);
        _f.Services.GetRequiredService<IServerConfigurationManager>().SaveConfiguration(JellyboostPruneConfiguration.Key, c);
    }

    private void SetSpace(int freePercent)
    {
        var free = VolumeBytes * freePercent / 100;
        SetSpace(free, free);
    }

    private void SetSpace(long stsFree, long ltsFree)
    {
        _f.Disk.Volumes.Clear();
        _f.Disk.Volumes.Add((_f.Sts, VolumeBytes, stsFree));
        _f.Disk.Volumes.Add((_f.Lts, VolumeBytes, ltsFree));
    }

    private async Task ClearNoticesAsync()
    {
        var db = _f.Services.GetRequiredService<JellyboostDatabase>().CreateContext();
        await using (db)
        {
            await db.PruneNotices.ExecuteDeleteAsync();
            await db.PruneKeepForever.ExecuteDeleteAsync();
        }
    }

    private async Task AgeAllAsync(IEnumerable<MovieRef> movies, int days)
    {
        foreach (var m in movies)
        {
            await AgeAsync(m.Item, days);
        }
    }

    private async Task AgeAsync(BaseItem item, int days)
    {
        item.DateCreated = DateTime.UtcNow.AddDays(-days);
        await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        _aged.Add(item.Id);
    }

    private void PlayedAt(User user, BaseItem item, DateTime at)
        => Save(user, item, d =>
        {
            d.Played = true;
            d.PlayCount = 1;
            d.LastPlayedDate = at;
        });

    private static void MarkPaused(UserItemData d, DateTime at)
    {
        d.PlaybackPositionTicks = TimeSpan.FromMinutes(10).Ticks;
        d.LastPlayedDate = at;
    }

    private void Favorite(BaseItem item) => Save(Admin, item, d => d.IsFavorite = true);

    private void Save(User user, BaseItem item, Action<UserItemData> change)
    {
        var data = UserData.GetUserData(user, item) ?? new UserItemData { Key = item.GetUserDataKeys()[0] };
        change(data);
        UserData.SaveUserData(user, item, data, UserDataSaveReason.Import, CancellationToken.None); // Import: no trigger reacts
    }

    private async Task<List<MovieRef>> MakeMoviesAsync(string library, string[] titles)
    {
        var root = await AddLibraryAsync(library, CollectionTypeOptions.movies, "Movie");
        _libraries.Add(library);
        for (var i = 0; i < titles.Length; i++)
        {
            Fake(Path.Combine(root, titles[i], titles[i] + ".mkv"), 50_000 + (i * 1000));
        }

        await ScanAsync();
        var list = new List<MovieRef>();
        foreach (var title in titles)
        {
            var path = Path.Combine(root, title, title + ".mkv");
            var movie = Assert.IsType<Movie>(Library.FindByPath(path, false));
            await SeedStreamsAsync(movie);
            list.Add(new MovieRef(movie, path, await File.ReadAllBytesAsync(path)));
        }

        return list;
    }

    private async Task<List<Show>> MakeSeriesAsync(string library, (string Name, int[] EpisodesPerSeason)[] specs, int episodeBytes = 10_000)
    {
        var root = await AddLibraryAsync(library, CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
        _libraries.Add(library);
        foreach (var (name, seasons) in specs)
        {
            for (var s = 1; s <= seasons.Length; s++)
            {
                for (var e = 1; e <= seasons[s - 1]; e++)
                {
                    Fake(Path.Combine(root, name, $"Season {s:00}", $"{name} S{s:00}E{e:00}.mkv"), episodeBytes + (s * 100) + e);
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

    private sealed record Show(Guid SeriesId, List<Guid> Seasons, List<Episode> Episodes);
}

internal static class PruneTestExtensions
{
    public static Guid ToGuid(this string? value) => Guid.Parse(value!);
}
