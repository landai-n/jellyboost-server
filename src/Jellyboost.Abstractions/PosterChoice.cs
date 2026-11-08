using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Extensions;
using MediaBrowser.Model.Providers;

namespace Jellyboost.Abstractions;

/// <summary>
/// Which of TMDB's images a title ends up with, so Discover can show the poster the library will show. Two choices exist:
/// the library's (upstream's TMDB image provider, see <see cref="LibraryPick{T}"/>) and the one in a reader's language
/// (Jellyboost.Languages, see <see cref="LanguagePick{T}"/>).
/// </summary>
public static class PosterChoice
{
    /// <summary>
    /// The image Jellyfin saves when a title is added to a library in <paramref name="libraryLanguage"/>: upstream ranks all of
    /// TMDB's images with <see cref="EnumerableExtensions.OrderByLanguageDescending"/> (that language, then none, then English,
    /// then the rest; then vote average to one decimal, then vote count) and keeps the first.
    /// </summary>
    /// <typeparam name="T">The image type.</typeparam>
    /// <param name="images">TMDB's images of one kind, in TMDB's order.</param>
    /// <param name="libraryLanguage">The library's metadata language.</param>
    /// <returns>The image, or null when there is none.</returns>
    public static T? LibraryPick<T>(IEnumerable<T> images, string? libraryLanguage)
        where T : class, IRankedImage
    {
        var language = libraryLanguage ?? string.Empty;
        var byInfo = new Dictionary<RemoteImageInfo, T>(ReferenceEqualityComparer.Instance);
        foreach (var image in images)
        {
            var info = new RemoteImageInfo
            {
                Url = image.FilePath,
                Language = AdjustLanguage(image.Language, language),
                CommunityRating = image.VoteAverage,
                VoteCount = image.VoteCount,
            };
            byInfo[info] = image;
        }

        var best = byInfo.Keys.OrderByLanguageDescending(language).FirstOrDefault();
        return best is null ? null : byInfo[best];
    }

    /// <summary>The best image exactly in a language: highest vote average, then vote count. SVGs are skipped.</summary>
    /// <typeparam name="T">The image type.</typeparam>
    /// <param name="images">TMDB's images of one kind.</param>
    /// <param name="language">The wanted language (<c>pt-BR</c> matches TMDB's <c>pt</c>).</param>
    /// <returns>The image, or null.</returns>
    public static T? LanguagePick<T>(IEnumerable<T> images, string language)
        where T : class, IRankedImage
    {
        var iso = IsoOf(language);
        return images
            .Where(i => string.Equals(i.Language, iso, StringComparison.OrdinalIgnoreCase))
            .Where(i => !i.FilePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.VoteAverage)
            .ThenByDescending(i => i.VoteCount)
            .FirstOrDefault();
    }

    /// <summary>
    /// The poster someone reading <paramref name="readerLanguage"/> sees once a title is in a library in
    /// <paramref name="libraryLanguage"/>: the one in their language when they read another one and TMDB has one, the library's otherwise.
    /// </summary>
    /// <typeparam name="T">The image type.</typeparam>
    /// <param name="posters">TMDB's posters, in TMDB's order.</param>
    /// <param name="libraryLanguage">The library's metadata language.</param>
    /// <param name="readerLanguage">The reader's metadata language.</param>
    /// <returns>The poster, or null when there is none.</returns>
    public static T? Predict<T>(IReadOnlyCollection<T> posters, string? libraryLanguage, string? readerLanguage)
        where T : class, IRankedImage
    {
        if (!string.IsNullOrEmpty(readerLanguage) && !SameLanguage(readerLanguage, libraryLanguage)
            && LanguagePick(posters, readerLanguage) is { } own)
        {
            return own;
        }

        return LibraryPick(posters, libraryLanguage);
    }

    /// <summary>The two-letter part of a language tag, lower case.</summary>
    /// <param name="language">A tag (<c>pt-BR</c>).</param>
    /// <returns>The ISO 639-1 code (<c>pt</c>).</returns>
    public static string IsoOf(string language)
    {
        var dash = language.IndexOf('-', StringComparison.Ordinal);
        return (dash < 0 ? language : language[..dash]).ToLowerInvariant();
    }

    // as Jellyboost.Languages' LanguageTags.SameLanguage: same language, and the same region when both name one
    private static bool SameLanguage(string wanted, string? library)
    {
        static (string Base, string? Region) Split(string? tag)
        {
            var parts = (tag ?? string.Empty).Trim().Replace('_', '-').Split('-', 2, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 0 ? (string.Empty, null) : (parts[0].ToLowerInvariant(), parts.Length == 2 ? parts[1].ToUpperInvariant() : null);
        }

        var a = Split(wanted);
        var b = Split(library);
        return a.Base == b.Base && (a.Region is null || b.Region is null || a.Region == b.Region);
    }

    // upstream's TmdbUtils.AdjustImageLanguage: "pt" counts as the library's "pt-BR"; "xx" is no language
    private static string? AdjustLanguage(string? imageLanguage, string requestLanguage)
    {
        if (!string.IsNullOrEmpty(imageLanguage)
            && requestLanguage.Length > 2
            && imageLanguage.Length == 2
            && requestLanguage.StartsWith(imageLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return requestLanguage;
        }

        return string.Equals(imageLanguage, "xx", StringComparison.OrdinalIgnoreCase) ? null : imageLanguage;
    }
}
