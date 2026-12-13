using Jellyboost.Abstractions;
using Xunit;

namespace Jellyboost.Discover.Tests;

/// <summary>The poster a title gets in the library, which Discover shows before it is there.</summary>
public sealed class PosterChoiceTests
{
    [Fact]
    public void TheLibraryTakesItsLanguageThenEnglishThenNoneThenTheRest()
    {
        // Jellyfin 12.x ranks English before no language (10.11 had them the other way round)
        var posters = new[] { P("/de", "de", 9.9), P("/en", "en", 9), P("/xx", "xx", 8), P("/fr", "fr", 1) };
        Assert.Equal("/fr", PosterChoice.LibraryPick(posters, "fr")?.FilePath);
        Assert.Equal("/en", PosterChoice.LibraryPick(posters, "it")?.FilePath);
        Assert.Equal("/xx", PosterChoice.LibraryPick(posters.Where(p => p.Language != "en"), "it")?.FilePath);
        Assert.Equal("/de", PosterChoice.LibraryPick(posters.Where(p => p.Language == "de"), "it")?.FilePath);
        Assert.Null(PosterChoice.LibraryPick(Array.Empty<Img>(), "fr"));
    }

    [Fact]
    public void TheLibraryRoundsTheRatingThenCountsVotesThenKeepsTmdbOrder()
    {
        // 7.04 and 7.0 are both 7.0 to Jellyfin: more votes wins; a full tie keeps TMDB's order
        Assert.Equal("/b", PosterChoice.LibraryPick(new[] { P("/a", "fr", 7.04, 1), P("/b", "fr", 7.0, 5) }, "fr")?.FilePath);
        Assert.Equal("/a", PosterChoice.LibraryPick(new[] { P("/a", "fr", 7, 5), P("/b", "fr", 7, 5) }, "fr")?.FilePath);
    }

    [Fact]
    public void ALibraryWithARegionTakesTheTwoLetterPosters()
    {
        Assert.Equal("/pt", PosterChoice.LibraryPick(new[] { P("/en", "en", 9), P("/pt", "pt", 1) }, "pt-BR")?.FilePath);
    }

    [Fact]
    public void AReaderOfAnotherLanguageGetsTheirOwnPosterWhenThereIsOne()
    {
        var posters = new[] { P("/fr", "fr", 1), P("/de-svg.svg", "de", 9), P("/de", "de", 5.05), P("/de-more", "de", 5.0, 99) };
        Assert.Equal("/fr", PosterChoice.Predict(posters, "fr", "fr-CA")?.FilePath); // same language
        Assert.Equal("/fr", PosterChoice.Predict(posters, "fr", null)?.FilePath);
        Assert.Equal("/de", PosterChoice.Predict(posters, "fr", "de")?.FilePath); // not rounded, SVGs skipped
        Assert.Equal("/fr", PosterChoice.Predict(posters, "fr", "es")?.FilePath); // none in Spanish: the library's
    }

    private static Img P(string path, string? language, double average, int count = 1) => new(path, language, average, count);

    private sealed record Img(string FilePath, string? Language, double VoteAverage, int VoteCount) : IRankedImage;
}
