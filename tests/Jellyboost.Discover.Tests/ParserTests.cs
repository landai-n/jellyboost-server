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
}
