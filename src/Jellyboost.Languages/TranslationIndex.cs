using System.Collections.Concurrent;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyboost.Languages;

/// <summary>
/// The translations of <c>ItemTranslations</c>, kept in memory per language: every item list reads them (text, sorting,
/// search), so they must not cost a query each. A language is loaded the first time someone asks for it; writes go to the
/// database and to memory. A library of a few thousand titles is a few megabytes per language.
/// </summary>
public sealed class TranslationIndex
{
    private readonly JellyboostDatabase _database;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, ItemTranslation>> _languages = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Initializes a new instance of the <see cref="TranslationIndex"/> class.</summary>
    /// <param name="database">The Jellyboost database.</param>
    public TranslationIndex(JellyboostDatabase database)
    {
        _database = database;
    }

    /// <summary>Gets the translation of an item.</summary>
    /// <param name="language">The wanted language.</param>
    /// <param name="itemId">The item.</param>
    /// <returns>The row (its fields may be null when TMDB had nothing), or null when it was never fetched.</returns>
    public ItemTranslation? Get(string language, Guid itemId) => Load(language).TryGetValue(itemId, out var row) ? row : null;

    /// <summary>Gets the items whose translated title contains a search term.</summary>
    /// <param name="language">The language.</param>
    /// <param name="cleanTerm">The term, cleaned with <see cref="SortNames.Clean"/>.</param>
    /// <returns>The items.</returns>
    public IReadOnlyList<Guid> Search(string language, string cleanTerm)
        => Load(language).Values.Where(t => t.CleanName is not null && t.CleanName.Contains(cleanTerm, StringComparison.Ordinal)).Select(t => t.ItemId).ToArray();

    /// <summary>Gets how far a language is: the items with some text from TMDB (episodes included), and the last fetch.</summary>
    /// <param name="language">The language.</param>
    /// <returns>The number of translated items, and when TMDB was last asked (UTC), null when never.</returns>
    public (int Translated, DateTime? LastFetchedAt) Stats(string language)
    {
        var rows = Load(language).Values;
        return (
            rows.Count(r => r.Name is not null || r.Overview is not null || r.Tagline is not null),
            rows.Count == 0 ? null : rows.Max(r => r.FetchedAt));
    }

    /// <summary>Saves translations (inserted or replaced) in the database and in memory.</summary>
    /// <param name="rows">The rows.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task SaveAsync(IReadOnlyCollection<ItemTranslation> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var ids = rows.Select(r => r.ItemId).Distinct().ToArray();
            var languages = rows.Select(r => r.Language).Distinct().ToArray();
            var existing = await context.ItemTranslations
                .Where(t => ids.Contains(t.ItemId) && languages.Contains(t.Language))
                .ToDictionaryAsync(t => (t.ItemId, t.Language), ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                if (existing.TryGetValue((row.ItemId, row.Language), out var current))
                {
                    context.Entry(current).CurrentValues.SetValues(row);
                }
                else
                {
                    context.ItemTranslations.Add(row);
                }
            }

            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        foreach (var row in rows)
        {
            if (_languages.TryGetValue(row.Language, out var loaded))
            {
                loaded[row.ItemId] = row;
            }
        }
    }

    /// <summary>Forgets every translation of an item (it was removed from the library).</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task RemoveAsync(Guid itemId, CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            await context.ItemTranslations.Where(t => t.ItemId == itemId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        foreach (var loaded in _languages.Values)
        {
            loaded.TryRemove(itemId, out _);
        }
    }

    private ConcurrentDictionary<Guid, ItemTranslation> Load(string language)
    {
        if (_languages.TryGetValue(language, out var loaded))
        {
            return loaded;
        }

        lock (_lock)
        {
            if (!_languages.TryGetValue(language, out loaded))
            {
                using var context = _database.CreateContext();
                var rows = context.ItemTranslations.AsNoTracking().Where(t => t.Language == language).ToList();
                loaded = new ConcurrentDictionary<Guid, ItemTranslation>(rows.ToDictionary(t => t.ItemId));
                _languages[language] = loaded;
            }

            return loaded;
        }
    }
}
