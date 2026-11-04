using System.Collections.Concurrent;
using Jellyboost.Abstractions;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyboost.Languages;

/// <summary>The languages of one person, as <see cref="UserLanguageStore"/> keeps them.</summary>
/// <param name="MetadataLanguage">The metadata language, or null for the library language.</param>
/// <param name="Understood">The languages the person understands, normalized, in the order given; empty when none.</param>
public sealed record UserLanguages(string? MetadataLanguage, IReadOnlyList<string> Understood)
{
    /// <summary>Nothing set.</summary>
    public static readonly UserLanguages None = new(null, []);
}

/// <summary>
/// The languages of each person (<c>UserLanguages</c>), kept in memory: the metadata language is read on every item request.
/// A handful of rows, loaded once.
/// </summary>
public sealed class UserLanguageStore : IUserMetadataLanguage
{
    private readonly JellyboostDatabase _database;
    private readonly Lock _lock = new();
    private ConcurrentDictionary<Guid, UserLanguages>? _users;

    /// <summary>Initializes a new instance of the <see cref="UserLanguageStore"/> class.</summary>
    /// <param name="database">The Jellyboost database.</param>
    public UserLanguageStore(JellyboostDatabase database)
    {
        _database = database;
    }

    /// <summary>Gets the languages of a person.</summary>
    /// <param name="userId">The user.</param>
    /// <returns>The languages; <see cref="UserLanguages.None"/> when nothing was set.</returns>
    public UserLanguages Get(Guid userId) => Load().TryGetValue(userId, out var languages) ? languages : UserLanguages.None;

    /// <summary>Gets the language a person reads metadata in.</summary>
    /// <param name="userId">The user.</param>
    /// <returns>The language, or null for the library language.</returns>
    public string? GetMetadataLanguage(Guid userId) => Get(userId).MetadataLanguage;

    /// <summary>Gets the languages of everybody who set some.</summary>
    /// <returns>The languages per user.</returns>
    public IReadOnlyDictionary<Guid, UserLanguages> All() => new Dictionary<Guid, UserLanguages>(Load());

    /// <summary>Gets the metadata languages somebody reads, each once: the ones the fetcher asks TMDB for.</summary>
    /// <returns>The languages.</returns>
    public IReadOnlyList<string> Wanted()
        => Load().Values.Select(u => u.MetadataLanguage).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Sets the languages of a person.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="metadataLanguage">The metadata language (normalized here), or null for the library language.</param>
    /// <param name="understood">The languages the person understands (normalized and de-duplicated here).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True when nobody read that metadata language before (the fetcher has work to do).</returns>
    public async Task<bool> SetAsync(Guid userId, string? metadataLanguage, IEnumerable<string> understood, CancellationToken ct)
    {
        var value = new UserLanguages(
            LanguageTags.Normalize(metadataLanguage),
            understood.Select(LanguageTags.Normalize).OfType<string>().Distinct(StringComparer.Ordinal).ToArray());
        var users = Load();
        var isNew = value.MetadataLanguage is not null && !Wanted().Contains(value.MetadataLanguage, StringComparer.Ordinal);
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var row = await context.UserLanguages.FirstOrDefaultAsync(u => u.UserId == userId, ct).ConfigureAwait(false);
            var empty = value.MetadataLanguage is null && value.Understood.Count == 0;
            if (empty)
            {
                if (row is not null)
                {
                    context.UserLanguages.Remove(row);
                }
            }
            else
            {
                if (row is null)
                {
                    row = new UserLanguage { UserId = userId };
                    context.UserLanguages.Add(row);
                }

                row.MetadataLanguage = value.MetadataLanguage;
                row.UnderstoodLanguages = string.Join(',', value.Understood);
                row.UpdatedAt = DateTime.UtcNow;
            }

            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            if (empty)
            {
                users.TryRemove(userId, out _);
            }
            else
            {
                users[userId] = value;
            }
        }

        return isNew;
    }

    private static UserLanguages FromRow(UserLanguage row)
        => new(row.MetadataLanguage, row.UnderstoodLanguages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private ConcurrentDictionary<Guid, UserLanguages> Load()
    {
        if (_users is { } loaded)
        {
            return loaded;
        }

        lock (_lock)
        {
            if (_users is null)
            {
                using var context = _database.CreateContext();
                _users = new ConcurrentDictionary<Guid, UserLanguages>(context.UserLanguages.AsNoTracking().ToList().ToDictionary(u => u.UserId, FromRow));
            }

            return _users;
        }
    }
}
