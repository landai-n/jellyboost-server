namespace Jellyboost.Languages;

/// <summary>
/// Language tags as Jellyfin and TMDB write them: a two-letter language (<c>fr</c>), optionally with a region (<c>pt-BR</c>).
/// </summary>
public static class LanguageTags
{
    /// <summary>
    /// The household languages: the ones the Releases tiers look for in a copy (French and English, see MULTILINGUAL.md part 2).
    /// Understood languages outside them are listed to the administrator.
    /// </summary>
    public static readonly IReadOnlyList<string> Household = ["fr", "en"];

    /// <summary>Canonical form: lower-case language, upper-case region (<c>PT-br</c> → <c>pt-BR</c>); null for empty input.</summary>
    /// <param name="tag">The tag.</param>
    /// <returns>The tag, or null.</returns>
    public static string? Normalize(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        var parts = tag.Trim().Replace('_', '-').Split('-', 2, StringSplitOptions.RemoveEmptyEntries);
        var language = parts[0].ToLowerInvariant();
        return parts.Length == 1 ? language : language + "-" + parts[1].ToUpperInvariant();
    }

    /// <summary>The language without its region (<c>pt-BR</c> → <c>pt</c>).</summary>
    /// <param name="tag">The tag.</param>
    /// <returns>The language, lower case; empty for empty input.</returns>
    public static string Base(string? tag) => Normalize(tag)?.Split('-')[0] ?? string.Empty;

    /// <summary>The region of a tag (<c>pt-BR</c> → <c>BR</c>), or null.</summary>
    /// <param name="tag">The tag.</param>
    /// <returns>The region, upper case, or null.</returns>
    public static string? Region(string? tag)
    {
        var parts = Normalize(tag)?.Split('-');
        return parts is { Length: 2 } ? parts[1] : null;
    }

    /// <summary>
    /// Whether text in <paramref name="library"/> already reads as <paramref name="wanted"/>: same language, and the same region
    /// when both name one (<c>fr</c> and <c>fr-CA</c> match; <c>pt-BR</c> and <c>pt-PT</c> do not).
    /// </summary>
    /// <param name="wanted">The language a person reads.</param>
    /// <param name="library">The language of the library text.</param>
    /// <returns>True when nothing needs translating.</returns>
    public static bool SameLanguage(string? wanted, string? library)
    {
        if (Base(wanted) != Base(library))
        {
            return false;
        }

        var a = Region(wanted);
        var b = Region(library);
        return a is null || b is null || a == b;
    }

    /// <summary>
    /// Picks the TMDB variant for a wanted language among the available ones (<c>language-REGION</c> tags): the exact tag first,
    /// then the server's metadata country (<c>fr</c> + <c>FR</c> → <c>fr-FR</c>), then the language's own country
    /// (<c>de-DE</c>), then <c>en-US</c> for English, then the first one.
    /// </summary>
    /// <param name="wanted">The wanted language.</param>
    /// <param name="available">The tags TMDB has.</param>
    /// <param name="serverCountry">The server's metadata country code, or null.</param>
    /// <returns>The tag to use, or null when TMDB has nothing in that language.</returns>
    public static string? PickVariant(string wanted, IEnumerable<string> available, string? serverCountry)
    {
        var language = Base(wanted);
        var candidates = available.Select(Normalize).OfType<string>().Where(t => Base(t) == language).Distinct().ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        var exact = Normalize(wanted);
        string? Find(string? region) => region is null ? null : candidates.FirstOrDefault(t => string.Equals(Region(t), region, StringComparison.OrdinalIgnoreCase));
        return candidates.FirstOrDefault(t => t == exact)
            ?? (Region(wanted) is null ? Find(serverCountry) ?? Find(language) ?? (language == "en" ? Find("US") : null) : null)
            ?? candidates[0];
    }
}
