using Jellyboost.Discover.Feeds;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class RecommendationsTests
{
    private static Seed S(int id, string title, double weight = 1) => new() { MediaType = "movie", TmdbId = id, Title = title, Weight = weight };

    private static Seed Fav(int id, string title) => new() { MediaType = "movie", TmdbId = id, Title = title, Weight = WatchHistory.FavoriteWeight, Favorite = true };

    private static Dictionary<string, List<string>> Recs(params (int Seed, int[] Ids)[] lists)
        => lists.ToDictionary(l => "movie:" + l.Seed, l => l.Ids.Select(i => "movie:" + i).ToList());

    [Fact]
    public void TitlesRecommendedBySeveralWatchesComeFirst()
    {
        var seeds = new[] { S(1, "Dune"), S(2, "Arrival") };
        var r = Recommender.Rank(seeds, Recs((1, new[] { 10, 20 }), (2, new[] { 30, 20 })), new HashSet<string>());
        Assert.Equal(new[] { "movie:20", "movie:10", "movie:30" }, r.Select(c => c.Key));
    }

    [Fact]
    public void RecentWatchesWeighMoreAndNameTheReason()
    {
        var seeds = new[] { S(1, "Old", 0.1), S(2, "Recent", 1) };
        var r = Recommender.Rank(seeds, Recs((1, new[] { 10, 40 }), (2, new[] { 30, 40 })), new HashSet<string>());
        // 40: both; then 30 (recent) far above 10 (old)
        Assert.Equal(new[] { "movie:40", "movie:30", "movie:10" }, r.Select(c => c.Key));
        Assert.Equal("Recent", r.Single(c => c.Key == "movie:40").Because);
        Assert.Equal("Old", r.Single(c => c.Key == "movie:10").Because);
    }

    [Fact]
    public void NeverRecommendsWhatWasWatched()
    {
        var seeds = new[] { S(1, "Dune"), S(2, "Arrival") };
        var r = Recommender.Rank(seeds, Recs((1, new[] { 2, 10, 11 })), new HashSet<string> { "movie:11" });
        Assert.Equal(new[] { "movie:10" }, r.Select(c => c.Key));
        Assert.Empty(Recommender.Rank(Array.Empty<Seed>(), Recs(), new HashSet<string>()));
    }

    [Fact]
    public void WeightHalvesEveryTwoMonthsAndFavouritesCountMore()
    {
        var now = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(1, WatchHistory.Weight(now, false, now), 3);
        Assert.Equal(0.5, WatchHistory.Weight(now.AddDays(-60), false, now), 3);
        Assert.Equal(1.5, WatchHistory.Weight(now, true, now), 3);
    }
    [Fact]
    public void FavouritesBecomeSeedsAndKeepTheLargerWeight()
    {
        var history = new List<Seed> { S(1, "Watched", 0.2) };
        var fav = new[] { Fav(1, "Watched"), Fav(2, "Fav") };
        var merged = WatchHistory.MergeFavorites(history, fav, 12);
        Assert.Equal(new[] { "movie:1", "movie:2" }, merged.Select(s => s.Key));
        Assert.All(merged, s => Assert.Equal(1.5, s.Weight, 3));
        Assert.All(merged, s => Assert.True(s.Favorite));
    }

    [Fact]
    public void ATitleSeededTwiceIsKeptOnce()
    {
        // two library items with the same TMDB id (two copies of a movie, or an old Archiverr stub)
        var history = new List<Seed> { S(1, "Copy A", 0.2), S(1, "Copy B", 0.7), S(2, "Other", 0.1) };
        var merged = WatchHistory.MergeFavorites(history, new[] { Fav(1, "Copy A"), Fav(1, "Copy B") }, 12);
        Assert.Equal(new[] { "movie:1", "movie:2" }, merged.Select(s => s.Key));
        Assert.Equal(1.5, merged[0].Weight, 3);
    }

    [Fact]
    public void FavouriteSeedsAreCappedPerType()
    {
        var fav = Enumerable.Range(1, 5).Select(i => S(i, "F" + i, 1.5))
            .Append(new Seed { MediaType = "tv", TmdbId = 9, Title = "Show", Weight = 1.5 });
        var merged = WatchHistory.MergeFavorites(new List<Seed>(), fav, 3);
        Assert.Equal(new[] { "movie:1", "movie:2", "movie:3", "tv:9" }, merged.Select(s => s.Key));
    }

    [Fact]
    public void AFavouriteOutweighsOldHistory()
    {
        var seeds = WatchHistory.MergeFavorites(new List<Seed> { S(1, "Old", 0.1) }, new[] { Fav(2, "Scream") }, 12);
        var r = Recommender.Rank(seeds, Recs((1, new[] { 10 }), (2, new[] { 20 })), new HashSet<string>());
        Assert.Equal(new[] { "movie:20", "movie:10" }, r.Select(c => c.Key));
        Assert.Equal("Scream", r[0].Because);
        Assert.True(r[0].BecauseFavorite);
        Assert.False(r[1].BecauseFavorite);
    }

    [Fact]
    public void OneSourceDoesNotFillTheRow()
    {
        var items = new[] { ("a", "Spider"), ("b", "Spider"), ("c", "Spider"), ("d", "Midsommar"), ("e", "Spider"), ("f", "Carrie") };
        var r = Recommender.Diversify(items, i => i.Item2, 2);
        Assert.Equal(new[] { "a", "b", "d", "f", "c", "e" }, r.Select(i => i.Item1));
    }

    [Fact]
    public void LaterRecommendationsStillCount()
    {
        // the 40th of a list is worth little, but more than nothing
        var ids = Enumerable.Range(100, Recommender.ListSize).ToArray();
        var r = Recommender.Rank(new[] { S(1, "Dune") }, Recs((1, ids)), new HashSet<string>());
        Assert.Equal(Recommender.ListSize, r.Count);
        Assert.True(r[^1].Score > 0 && r[^1].Score < r[0].Score);
    }

    [Fact]
    public void ArchivedTitlesComeLast()
    {
        var items = new[] { ("a", "Spider", true), ("b", "Spider", false), ("c", "Spider", false), ("d", "Midsommar", true), ("e", "Midsommar", false) };
        var r = Recommender.Diversify(items, i => i.Item2, i => i.Item3, 1);
        // not archived (one per source first), then archived
        Assert.Equal(new[] { "b", "e", "c", "a", "d" }, r.Select(i => i.Item1));
    }
}
