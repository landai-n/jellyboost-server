namespace Jellyboost.Trailers;

/// <summary>One video of a title on TMDB.</summary>
/// <param name="Key">The YouTube video id.</param>
/// <param name="Name">Its title.</param>
/// <param name="Type"><c>Trailer</c>, <c>Teaser</c>, <c>Clip</c>...</param>
/// <param name="Language">Its language (<c>iso_639_1</c>), or null.</param>
/// <param name="Official">Whether the studio published it.</param>
/// <param name="PublishedAt">When (ISO 8601).</param>
public sealed record TrailerVideo(string Key, string? Name, string? Type, string? Language, bool Official, string? PublishedAt);

/// <summary>Which trailer someone reading a language gets (the rule of Discover's previews).</summary>
public static class TrailerRanking
{
    /// <summary>The two-letter language of a tag (<c>pt-BR</c> → <c>pt</c>), lower case; null when empty.</summary>
    /// <param name="tag">The language tag.</param>
    /// <returns>The language, or null.</returns>
    public static string? Language(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        tag = tag.Trim();
        var dash = tag.IndexOfAny(['-', '_']);
        return (dash > 0 ? tag[..dash] : tag).ToLowerInvariant();
    }

    /// <summary>
    /// YouTube trailers, then teasers: in the reader's language, else English, else any; official ones first, then the newest
    /// (a series' latest season). Clips, featurettes and spots are left out.
    /// </summary>
    /// <param name="videos">The title's videos.</param>
    /// <param name="language">The two-letter language.</param>
    /// <returns>The video ids, best first.</returns>
    public static string[] Rank(IEnumerable<TrailerVideo> videos, string language)
        => videos
            .Where(v => v.Key is { Length: 11 })
            .Select(v => (Video: v, Kind: Kind(v.Type)))
            .Where(v => v.Kind >= 0)
            .OrderBy(v => LanguageRank(v.Video.Language, language))
            .ThenBy(v => v.Kind)
            .ThenByDescending(v => v.Video.Official)
            .ThenByDescending(v => v.Video.PublishedAt, StringComparer.Ordinal)
            .Select(v => v.Video.Key)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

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
