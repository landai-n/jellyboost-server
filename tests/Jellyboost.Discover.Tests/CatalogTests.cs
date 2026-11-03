using Jellyboost.Discover.Feeds;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class CatalogTests
{
    [Fact]
    public void FirstSnapshotIsABaselineThenNewcomersAreDated()
    {
        var state = new CatalogState();
        var d1 = new DateOnly(2026, 10, 1);
        Assert.False(CatalogTracker.HasBaseline(state, 8, "movie"));
        Assert.Equal(0, CatalogTracker.Record(state, 8, "movie", new[] { 1, 2, 3 }, d1));
        Assert.True(CatalogTracker.HasBaseline(state, 8, "movie"));
        Assert.Empty(CatalogTracker.Recent(state, 8, "movie", 14, d1));

        Assert.Equal(1, CatalogTracker.Record(state, 8, "movie", new[] { 2, 3, 4 }, d1.AddDays(1)));
        Assert.Equal(2, CatalogTracker.Record(state, 8, "movie", new[] { 4, 5, 6 }, d1.AddDays(3)));
        // 1 left the catalogue and comes back: it was seen before, so it is not "new"
        Assert.Equal(0, CatalogTracker.Record(state, 8, "movie", new[] { 1 }, d1.AddDays(4)));

        var recent = CatalogTracker.Recent(state, 8, "movie", 14, d1.AddDays(4));
        // newest first: 5 and 6 arrived on day 3, 4 on day 1
        Assert.Equal(new[] { 5, 6 }, recent.Take(2).Select(r => r.TmdbId).OrderBy(x => x));
        Assert.Equal(4, recent[2].TmdbId);
        Assert.Equal("2026-10-04", recent[0].FirstSeen);
        Assert.Equal(3, recent.Count);

        // the window moves on
        Assert.Equal(new[] { 5, 6 }, CatalogTracker.Recent(state, 8, "movie", 1, d1.AddDays(4)).Select(r => r.TmdbId).OrderBy(x => x));
        // other providers / types are independent
        Assert.Empty(CatalogTracker.Recent(state, 8, "tv", 14, d1.AddDays(4)));
        Assert.False(CatalogTracker.HasBaseline(state, 119, "movie"));
    }
}
