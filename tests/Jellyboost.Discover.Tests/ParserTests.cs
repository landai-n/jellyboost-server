using Jellyboost.Discover.Feeds;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class ParserTests
{
    [Fact]
    public async Task KeepsLatestWeekOfTheRegionOnly()
    {
        using var reader = new StreamReader(Path.Combine(AppContext.BaseDirectory, "Fixtures", "top10.tsv"));
        var snap = await NetflixTop10Parser.ParseAsync(reader, "fr", CancellationToken.None);

        Assert.Equal("FR", snap.Region);
        Assert.Equal("2026-10-18", snap.Week);
        Assert.Equal(new[] { "movie:1:Animals", "movie:2:Untouchable", "tv:1:Below" },
            snap.Entries.Select(e => $"{e.MediaType}:{e.Rank}:{e.ShowTitle}"));
        Assert.Null(snap.Entries[0].SeasonTitle);
        Assert.Equal("Below: Limited Series", snap.Entries[2].SeasonTitle);
    }

    [Fact]
    public async Task RejectsUnknownFormat()
    {
        using var reader = new StringReader("a\tb\n1\t2\n");
        await Assert.ThrowsAsync<FormatException>(() => NetflixTop10Parser.ParseAsync(reader, "FR", CancellationToken.None));
    }

    [Fact]
    public void ASeriesRankedForSeveralSeasonsShowsOnceAtItsBestPlace()
    {
        static Top10Entry E(string type, int rank, string season, int? id) => new() { MediaType = type, Rank = rank, ShowTitle = season, SeasonTitle = season, TmdbId = id };
        var snap = new Top10Snapshot
        {
            Entries =
            {
                E("tv", 1, "Lupin: Part 4", 96677), E("tv", 2, "Djadel Show", 339290), E("tv", 3, "Lupin: Part 1", 96677),
                E("tv", 4, "Lupin: Part 3", 96677), E("tv", 5, "Unmatched", null), E("tv", 6, "Below", 285322),
                E("movie", 1, "Le clan", 1000094), E("movie", 2, "Collision Course", 1571955),
            },
        };

        var tv = FeedService.Top10Entries(snap, "tv");
        Assert.Equal(new[] { 96677, 339290, 285322 }, tv.Select(e => e.TmdbId!.Value));
        Assert.Equal(new[] { 1, 2, 3 }, tv.Select(e => e.Rank));
        Assert.Equal("Lupin: Part 4", tv[0].SeasonTitle);

        var all = FeedService.Top10Entries(snap, "all");
        Assert.Equal(new[] { ("movie", 1), ("tv", 1), ("movie", 2), ("tv", 2), ("tv", 3) }, all.Select(e => (e.MediaType, e.Rank)));
    }
}
