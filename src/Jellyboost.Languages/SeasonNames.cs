using System.Collections.Concurrent;
using System.Globalization;
using MediaBrowser.Model.Globalization;

namespace Jellyboost.Languages;

/// <summary>
/// The "Season N" names Jellyfin writes when a season has none (<c>SeasonResolver</c>, <c>SeriesMetadataService</c>), in the
/// server's interface language. When TMDB has no season name either, the name is written again in the reader's language
/// with the server's own <c>NameSeasonNumber</c> string ("Saison 2", "Staffel 2").
/// </summary>
public sealed class SeasonNames
{
    private const string Phrase = "NameSeasonNumber";

    private readonly ILocalizationManager _localization;
    private readonly ConcurrentDictionary<string, string?> _cultures = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="SeasonNames"/> class.</summary>
    /// <param name="localization">The localization manager (the server's strings, in its interface language by default).</param>
    public SeasonNames(ILocalizationManager localization)
    {
        _localization = localization;
    }

    /// <summary>Gets a season's name in a language, when the library name is the one Jellyfin made up.</summary>
    /// <param name="libraryName">The name in the library.</param>
    /// <param name="seasonNumber">The season number.</param>
    /// <param name="language">The reader's language.</param>
    /// <returns>"Season N" in that language, or null when the library name is a real one or the language has no string.</returns>
    public string? Translate(string? libraryName, int? seasonNumber, string language)
    {
        if (seasonNumber is not > 0 || string.IsNullOrEmpty(libraryName))
        {
            return null;
        }

        var generated = Format(_localization.GetLocalizedString(Phrase), seasonNumber.Value);
        if (!string.Equals(libraryName, generated, StringComparison.Ordinal) || Culture(language) is not { } culture)
        {
            return null;
        }

        var name = Format(_localization.GetLocalizedString(Phrase, culture), seasonNumber.Value);
        return string.Equals(name, libraryName, StringComparison.Ordinal) ? null : name;
    }

    private static string Format(string pattern, int number) => string.Format(CultureInfo.InvariantCulture, pattern, number);

    /// <summary>The server's interface culture for a language: the exact tag, else the bare language, else its main region.</summary>
    private string? Culture(string language) => _cultures.GetOrAdd(language, l =>
    {
        var options = _localization.GetLocalizationOptions().Select(o => o.Value).ToArray();
        var tag = LanguageTags.Normalize(l);
        var lang = LanguageTags.Base(l);
        bool Is(string candidate, string? wanted) => wanted is not null && string.Equals(candidate, wanted, StringComparison.OrdinalIgnoreCase);
        return options.FirstOrDefault(o => Is(o, tag))
            ?? options.FirstOrDefault(o => Is(o, lang))
            ?? options.FirstOrDefault(o => Is(o, lang + "-" + lang.ToUpperInvariant()))
            ?? (lang == "en" ? "en-US" : null)
            ?? options.FirstOrDefault(o => LanguageTags.Base(o) == lang);
    });
}
