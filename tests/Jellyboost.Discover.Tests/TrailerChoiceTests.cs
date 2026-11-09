using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Tmdb;
using Xunit;

namespace Jellyboost.Discover.Tests;

/// <summary>The YouTube trailer a Discover card previews.</summary>
public sealed class TrailerChoiceTests
{
    [Fact]
    public void TheReadersLanguageThenEnglishThenAny()
    {
        var videos = new[] { V("ddddddddddd", "de"), V("eeeeeeeeeee", "en"), V("fffffffffff", "fr") };
        Assert.Equal("fffffffffff", TrailerChoice.Pick(videos, "fr"));
        Assert.Equal("eeeeeeeeeee", TrailerChoice.Pick(videos, "it"));
        Assert.Equal("ddddddddddd", TrailerChoice.Pick(videos.Take(1), "it"));
    }

    [Fact]
    public void TrailersBeforeTeasersThenOfficialThenNewest()
    {
        Assert.Equal("trailer0001", TrailerChoice.Pick(new[] { V("teaser00001", "en", "Teaser"), V("trailer0001", "en") }, "en"));
        Assert.Equal("official001", TrailerChoice.Pick(new[] { V("fanmade0001", "en", official: false), V("official001", "en") }, "en"));
        Assert.Equal("season00002", TrailerChoice.Pick(new[] { V("season00001", "en", at: "2023-01-01T00:00:00.000Z"), V("season00002", "en", at: "2025-01-01T00:00:00.000Z") }, "en"));
    }

    [Fact]
    public void OnlyYouTubeTrailersAndTeasers()
    {
        Assert.Null(TrailerChoice.Pick(new[] { V("clip0000001", "en", "Clip"), V("vimeo000001", "en", site: "Vimeo"), V("short", "en") }, "en"));
        Assert.Null(TrailerChoice.Pick(Array.Empty<TmdbVideo>(), "en"));
    }

    [Theory]
    [InlineData("fr-FR", "fr")]
    [InlineData("en", "en")]
    [InlineData("PT-br", "pt")]
    public void TheLanguageOfALocale(string locale, string language) => Assert.Equal(language, TrailerChoice.Language(locale));

    private static TmdbVideo V(string key, string language, string type = "Trailer", bool official = true, string site = "YouTube", string at = "2024-01-01T00:00:00.000Z")
        => new() { Key = key, Language = language, Type = type, Official = official, Site = site, PublishedAt = at };
}
