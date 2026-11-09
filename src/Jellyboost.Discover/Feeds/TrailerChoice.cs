using Jellyboost.Discover.Tmdb;

namespace Jellyboost.Discover.Feeds;

/// <summary>The YouTube trailer a Discover card previews.</summary>
public static class TrailerChoice
{
    /// <summary>The two-letter language of a locale ("fr-FR" -> "fr").</summary>
    public static string Language(string locale)
    {
        var dash = locale.IndexOf('-', StringComparison.Ordinal);
        return (dash > 0 ? locale[..dash] : locale).ToLowerInvariant();
    }

    /// <summary>
    /// A YouTube trailer, else teaser: in the reader's language, else English, else any; official ones first, then the newest
    /// (a series' latest season). Null when the title has none.
    /// </summary>
    public static string? Pick(IEnumerable<TmdbVideo> videos, string language)
        => videos
            .Where(v => string.Equals(v.Site, "YouTube", StringComparison.OrdinalIgnoreCase) && v.Key is { Length: 11 })
            .Select(v => (Video: v, Kind: Kind(v.Type)))
            .Where(v => v.Kind >= 0)
            .OrderBy(v => LanguageRank(v.Video.Language, language))
            .ThenBy(v => v.Kind)
            .ThenByDescending(v => v.Video.Official)
            .ThenByDescending(v => v.Video.PublishedAt, StringComparer.Ordinal)
            .Select(v => v.Video.Key)
            .FirstOrDefault();

    private static int Kind(string? type) => type switch
    {
        "Trailer" => 0,
        "Teaser" => 1,
        _ => -1,
    };

    private static int LanguageRank(string? video, string language)
    {
        if (string.Equals(video, language, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return string.Equals(video, "en", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
    }
}
