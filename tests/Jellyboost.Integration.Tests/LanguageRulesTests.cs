using Jellyboost.Languages;
using MediaBrowser.Model.Configuration;
using Xunit;

namespace Jellyboost.Integration.Tests;

/// <summary>Language tags, sort keys and TMDB placeholders: the rules the translations rely on.</summary>
public sealed class LanguageRulesTests
{
    [Theory]
    [InlineData("FR", "fr")]
    [InlineData("pt_br", "pt-BR")]
    [InlineData(" en-us ", "en-US")]
    [InlineData("", null)]
    public void Normalize(string tag, string? expected) => Assert.Equal(expected, LanguageTags.Normalize(tag));

    [Theory]
    [InlineData("fr", "fr", true)]
    [InlineData("fr", "fr-CA", true)]
    [InlineData("pt-BR", "pt", true)]
    [InlineData("pt-BR", "pt-PT", false)]
    [InlineData("en", "fr", false)]
    [InlineData("en", null, false)]
    public void SameLanguage(string wanted, string? library, bool expected) => Assert.Equal(expected, LanguageTags.SameLanguage(wanted, library));

    [Theory]
    [InlineData("pt-BR", "pt-PT,pt-BR", "FR", "pt-BR")] // exact tag first
    [InlineData("fr", "fr-CA,fr-FR", "FR", "fr-FR")] // the server's country
    [InlineData("fr", "fr-CA,fr-FR", "US", "fr-FR")] // the language's own country
    [InlineData("en", "en-GB,en-US", "FR", "en-US")] // English: US
    [InlineData("fr", "fr-CA", "FR", "fr-CA")] // any variant
    [InlineData("pt-BR", "pt-PT", "FR", "pt-PT")] // the other variant beats nothing
    [InlineData("de", "fr-FR,en-US", "FR", null)] // nothing in that language
    public void PickVariant(string wanted, string available, string country, string? expected)
        => Assert.Equal(expected, LanguageTags.PickVariant(wanted, available.Split(','), country));

    [Theory]
    [InlineData("The Lion King", "en", "lion king")]
    [InlineData("Le Roi Lion", "fr", "roi lion")]
    [InlineData("L'Arnaque", "fr", "arnaque")]
    [InlineData("Les Aventuriers de l'arche perdue", "fr", "aventuriers de larche perdue")]
    [InlineData("Die Hard", "de", "hard")]
    [InlineData("Ocean's 11", "en", "oceans 0000000011")]
    [InlineData("Amélie", "fr", "amelie")]
    public void SortName(string name, string language, string expected)
        => Assert.Equal(expected, SortNames.Create(name, language, new ServerConfiguration()));

    [Fact]
    public void CleanName() => Assert.Equal("la reine des neiges", SortNames.Clean("La Reine des Neiges"));

    [Theory]
    [InlineData("Episode 3", true)]
    [InlineData("Épisode 12", true)]
    [InlineData("Folge 2", true)]
    [InlineData("第3話", true)]
    [InlineData(null, true)]
    [InlineData("The Episode", false)]
    [InlineData("Pilot", false)]
    public void PlaceholderEpisodeName(string? name, bool expected) => Assert.Equal(expected, TranslationFetcher.IsPlaceholderEpisodeName(name));
}
