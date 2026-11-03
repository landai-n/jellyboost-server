using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Storage;
using Xunit;

namespace Jellyboost.Discover.Tests;

public sealed class StateStoreTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void EmptyDatabaseLoadsEmptyState()
    {
        var store = _db.NewStore();
        Assert.Empty(store.LoadTitleMap());
        Assert.Empty(store.LoadRequests());
        Assert.Empty(store.LoadForYou());
        Assert.Empty(store.LoadTop10().Entries);
        var catalog = store.LoadCatalog();
        Assert.Null(catalog.LastRun);
        Assert.Empty(catalog.Baselines);
        Assert.Empty(catalog.FirstSeen);
    }

    [Fact]
    public void TitleMapIsReplacedNotMerged()
    {
        var store = _db.NewStore();
        store.SaveTitleMap(new() { ["movie|a"] = 1, ["tv|b"] = 2 });
        store.SaveTitleMap(new() { ["movie|a"] = 10, ["tv|c"] = 3 });
        Assert.Equal(new Dictionary<string, int> { ["movie|a"] = 10, ["tv|c"] = 3 }, _db.NewStore().LoadTitleMap());
    }

    [Fact]
    public void Top10RoundTripsInOrder()
    {
        var snapshot = new Top10Snapshot
        {
            Region = "FR",
            Week = "2026-10-18",
            FetchedAt = new DateTime(2026, 11, 3, 8, 30, 0, DateTimeKind.Utc),
            Entries =
            {
                new() { MediaType = "tv", Rank = 1, ShowTitle = "Wednesday", SeasonTitle = "Wednesday: Season 2", TmdbId = 119051 },
                new() { MediaType = "movie", Rank = 2, ShowTitle = "KPop Demon Hunters" },
            },
        };
        _db.NewStore().SaveTop10(snapshot);

        // saving again with fewer entries drops the others
        var back = _db.NewStore().LoadTop10();
        Assert.Equal(("FR", "2026-10-18", snapshot.FetchedAt, DateTimeKind.Utc), (back.Region, back.Week, back.FetchedAt, back.FetchedAt.Kind));
        Assert.Equal(new[] { "Wednesday", "KPop Demon Hunters" }, back.Entries.Select(e => e.ShowTitle));
        Assert.Equal(("Wednesday: Season 2", 119051), (back.Entries[0].SeasonTitle, back.Entries[0].TmdbId));
        Assert.Null(back.Entries[1].TmdbId);

        snapshot.Entries.RemoveAt(0);
        _db.NewStore().SaveTop10(snapshot);
        Assert.Equal("KPop Demon Hunters", Assert.Single(_db.NewStore().LoadTop10().Entries).ShowTitle);
    }

    [Fact]
    public void RequestsRoundTripAndAreReplaced()
    {
        var at = new DateTime(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);
        var store = _db.NewStore();
        store.SaveRequests(new()
        {
            ["tv:1"] = new() { UserId = "u1", UserName = "alice", At = at, Seasons = { 1, 3 }, SearchedAt = at.AddHours(1) },
            ["movie:2"] = new() { UserId = "u2", At = at },
        });

        var back = _db.NewStore().LoadRequests();
        Assert.Equal(2, back.Count);
        Assert.Equal(("u1", "alice", at, at.AddHours(1)), (back["tv:1"].UserId, back["tv:1"].UserName, back["tv:1"].At, back["tv:1"].SearchedAt));
        Assert.Equal(new[] { 1, 3 }, back["tv:1"].Seasons);
        Assert.Null(back["movie:2"].UserName);
        Assert.Null(back["movie:2"].SearchedAt);
        Assert.Empty(back["movie:2"].Seasons);

        back.Remove("movie:2");
        back["tv:1"].Seasons.Add(4);
        _db.NewStore().SaveRequests(back);
        var again = _db.NewStore().LoadRequests();
        Assert.Equal(new[] { "tv:1" }, again.Keys);
        Assert.Equal(new[] { 1, 3, 4 }, again["tv:1"].Seasons);
    }

    [Fact]
    public void CatalogStateRoundTrips()
    {
        var state = new CatalogState { LastRun = "2026-11-03" };
        CatalogTracker.Record(state, 8, "movie", new[] { 1, 2, 3 }, new DateOnly(2026, 11, 2));
        CatalogTracker.Record(state, 8, "movie", new[] { 1, 4 }, new DateOnly(2026, 11, 3));
        CatalogTracker.Record(state, 119, "tv", new[] { 9 }, new DateOnly(2026, 11, 3));
        _db.NewStore().SaveCatalog(state);

        var back = _db.NewStore().LoadCatalog();
        Assert.Equal("2026-11-03", back.LastRun);
        Assert.Equal(state.Baselines, back.Baselines);
        Assert.Equal(state.FirstSeen.Keys.Order(), back.FirstSeen.Keys.Order());
        Assert.Equal(state.FirstSeen["8:movie"], back.FirstSeen["8:movie"]);
        Assert.Null(back.FirstSeen["8:movie"][1]);
        Assert.Equal("2026-11-03", back.FirstSeen["8:movie"][4]);
        Assert.Equal(new[] { (4, "2026-11-03") }, CatalogTracker.Recent(back, 8, "movie", 7, new DateOnly(2026, 11, 3)));

        // incremental saves, as the snapshot task does after each catalogue
        CatalogTracker.Record(back, 8, "movie", new[] { 5 }, new DateOnly(2026, 11, 4));
        back.LastRun = "2026-11-04";
        _db.NewStore().SaveCatalog(back);
        var latest = _db.NewStore().LoadCatalog();
        Assert.Equal("2026-11-04", latest.LastRun);
        Assert.Equal(5, latest.FirstSeen["8:movie"].Count);
    }

    [Fact]
    public void RecommendationListsSurviveARestart()
    {
        var page = new JellyboostDiscoverRowPage { Items = { new JellyboostDiscoverItem { TmdbId = 7, MediaType = "tv", Title = "Carrie", Because = "Midsommar", BecauseFavorite = true } } };
        _db.NewStore().SaveForYou(new() { ["u:all:True:fr"] = new() { At = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc), Signature = "1-2-3", Page = page } });

        var back = _db.NewStore().LoadForYou()["u:all:True:fr"];
        Assert.Equal("1-2-3", back.Signature);
        var item = back.Page.Items.Single();
        Assert.Equal((7, "tv", "Midsommar", true), (item.TmdbId, item.MediaType, item.Because, item.BecauseFavorite));

        _db.NewStore().SaveForYou(new());
        Assert.Empty(_db.NewStore().LoadForYou());
    }

    [Fact]
    public async Task MigrationIsIdempotentAndCreatesTheFile()
    {
        await _db.Database.EnsureMigratedAsync(CancellationToken.None);
        await _db.Database.EnsureMigratedAsync(CancellationToken.None);
        Assert.True(File.Exists(_db.DatabasePath));
        Assert.Equal("jellyboost.db", Path.GetFileName(_db.DatabasePath));
    }
}
