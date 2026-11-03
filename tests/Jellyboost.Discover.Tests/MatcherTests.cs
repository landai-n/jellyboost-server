using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Tmdb;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class MatcherTests
{
    private static TmdbResult R(int id, string type, string title, double pop) => new()
    {
        Id = id, MediaType = type, Title = type == "movie" ? title : null, Name = type == "tv" ? title : null, Popularity = pop,
    };

    [Fact]
    public void NormalizeIgnoresCaseAccentsAndPunctuation()
    {
        Assert.Equal("amelie s world 2", TitleMatcher.Normalize("  Amélie's   WORLD: 2! "));
    }

    [Fact]
    public void PrefersMostPopularExactMatchOfTheRightType()
    {
        var results = new[]
        {
            R(1, "tv", "Below", 99),
            R(2, "movie", "Below Her Mouth", 50),
            R(3, "movie", "Below", 5),
            R(4, "movie", "BELOW", 20),
        };
        Assert.Equal(4, TitleMatcher.Pick(results, "movie", "Below")!.Id);
        Assert.Equal(1, TitleMatcher.Pick(results, "tv", "Below")!.Id);
    }

    [Fact]
    public void FallsBackToTmdbOrderThenNull()
    {
        var results = new[] { R(7, "movie", "Something Else", 1), R(8, "movie", "Other", 100) };
        Assert.Equal(7, TitleMatcher.Pick(results, "movie", "Nope")!.Id);
        Assert.Null(TitleMatcher.Pick(results, "tv", "Nope"));
    }
}
