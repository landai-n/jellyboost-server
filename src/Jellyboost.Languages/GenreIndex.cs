using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Jellyboost.Languages.Tmdb;
using Microsoft.EntityFrameworkCore;

namespace Jellyboost.Languages;

/// <summary>
/// TMDB's genre names per language (<c>GenreTranslations</c>), kept in memory: a few dozen rows per language. A genre name
/// stored in the library is matched to its TMDB id through the lists of the library languages, then shown in the reader's
/// language. Genres that are not TMDB's (from NFO files or other providers) match nothing and stay as they are.
/// </summary>
public sealed class GenreIndex
{
    /// <summary>TMDB's two genre lists.</summary>
    public static readonly IReadOnlyList<string> MediaTypes = ["movie", "tv"];

    private readonly JellyboostDatabase _database;
    private readonly ITmdbTranslationSource _tmdb;
    private readonly Lock _lock = new();
    private IReadOnlyList<GenreTranslation>? _rows;

    /// <summary>Initializes a new instance of the <see cref="GenreIndex"/> class.</summary>
    /// <param name="database">The Jellyboost database.</param>
    /// <param name="tmdb">The TMDB source.</param>
    public GenreIndex(JellyboostDatabase database, ITmdbTranslationSource tmdb)
    {
        _database = database;
        _tmdb = tmdb;
    }

    /// <summary>Gets the TMDB list a kind of item takes its genres from.</summary>
    /// <param name="isTv">Whether the item is a series, a season or an episode.</param>
    /// <returns><c>tv</c> or <c>movie</c>.</returns>
    public static string MediaTypeOf(bool isTv) => isTv ? "tv" : "movie";

    /// <summary>Gets the name of a genre in a language.</summary>
    /// <param name="name">The genre name as the library stores it.</param>
    /// <param name="language">The language to show it in.</param>
    /// <param name="mediaType">The list of the item (<c>movie</c> or <c>tv</c>), tried first; null for a genre on its own.</param>
    /// <param name="libraryLanguage">The language the name is stored in, tried first; null when unknown.</param>
    /// <returns>The name in <paramref name="language"/>, or null when the genre is not TMDB's or TMDB has no name for it.</returns>
    public string? Translate(string name, string language, string? mediaType, string? libraryLanguage)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var rows = Load();
        var library = LanguageTags.Normalize(libraryLanguage);
        var source = rows
            .Where(r => string.Equals(r.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.MediaType == mediaType)
            .ThenByDescending(r => library is not null && LanguageTags.SameLanguage(r.Language, library))
            .FirstOrDefault();
        if (source is null)
        {
            return null;
        }

        var target = rows
            .Where(r => r.TmdbId == source.TmdbId && r.Language == language)
            .OrderByDescending(r => r.MediaType == source.MediaType)
            .FirstOrDefault();
        return target?.Name;
    }

    /// <summary>Gets when a language's lists were last fetched.</summary>
    /// <param name="language">The language.</param>
    /// <returns>The oldest fetch of its two lists (UTC), or null when one was never fetched.</returns>
    public DateTime? FetchedAt(string language)
    {
        var rows = Load().Where(r => r.Language == language).ToArray();
        return MediaTypes.All(t => rows.Any(r => r.MediaType == t)) ? rows.Min(r => r.FetchedAt) : null;
    }

    /// <summary>Fetches the genre lists of the languages that never had them or whose lists are older than <paramref name="maxAge"/>.</summary>
    /// <param name="languages">The languages: the wanted ones and the library ones.</param>
    /// <param name="maxAge">How old a list may be.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of lists fetched.</returns>
    public async Task<int> FetchAsync(IEnumerable<string> languages, TimeSpan maxAge, CancellationToken ct)
    {
        var since = DateTime.UtcNow - maxAge;
        var fetched = 0;
        foreach (var language in languages.Distinct(StringComparer.Ordinal))
        {
            if (FetchedAt(language) is { } at && at >= since)
            {
                continue;
            }

            foreach (var mediaType in MediaTypes)
            {
                var genres = await _tmdb.GetGenresAsync(mediaType, language, ct).ConfigureAwait(false);
                var now = DateTime.UtcNow;
                await SaveAsync(mediaType, language, genres.Select(g => new GenreTranslation { MediaType = mediaType, TmdbId = g.Id, Language = language, Name = g.Name, FetchedAt = now }).ToArray(), ct).ConfigureAwait(false);
                fetched++;
            }
        }

        return fetched;
    }

    private async Task SaveAsync(string mediaType, string language, IReadOnlyList<GenreTranslation> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return; // TMDB had nothing (or failed quietly): keep the old list
        }

        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            await context.GenreTranslations.Where(g => g.MediaType == mediaType && g.Language == language).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            context.GenreTranslations.AddRange(rows.DistinctBy(r => r.TmdbId));
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        lock (_lock)
        {
            _rows = null; // reloaded on the next read
        }
    }

    private IReadOnlyList<GenreTranslation> Load()
    {
        if (_rows is { } loaded)
        {
            return loaded;
        }

        lock (_lock)
        {
            if (_rows is null)
            {
                using var context = _database.CreateContext();
                _rows = context.GenreTranslations.AsNoTracking().ToList();
            }

            return _rows;
        }
    }
}
