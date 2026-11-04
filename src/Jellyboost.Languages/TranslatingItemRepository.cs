using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Languages;

/// <summary>
/// Wraps upstream's <see cref="IItemRepository"/> so that someone who reads another language than the library's gets lists
/// sorted by the titles they see, the A–Z bar on those titles, and search on the library's titles and theirs. Sorting, the
/// A–Z filters and search run in SQL against <c>jellyfin.db</c>, which cannot join <c>jellyboost.db</c>; so for those queries
/// this class asks upstream for the ids of the whole filtered set (every access rule and other filter still applied there),
/// orders and pages them in memory, then loads the page. Every other query, and everybody reading the library language, goes
/// straight through.
/// </summary>
public sealed class TranslatingItemRepository : IItemRepository
{
    /// <summary>Above this many ids, the query falls back to library order (and says so in the log).</summary>
    internal const int MaxIds = 20_000;

    private readonly IItemRepository _inner;
    private readonly UserLanguageStore _users;
    private readonly TranslationIndex _index;
    private readonly IDbContextFactory<JellyfinDbContext> _db;
    private readonly ILogger<TranslatingItemRepository> _logger;

    /// <summary>Initializes a new instance of the <see cref="TranslatingItemRepository"/> class.</summary>
    /// <param name="inner">Upstream's repository.</param>
    /// <param name="users">The languages people read.</param>
    /// <param name="index">The translations.</param>
    /// <param name="db">The Jellyfin database (library sort names of the ids).</param>
    /// <param name="logger">The logger.</param>
    public TranslatingItemRepository(IItemRepository inner, UserLanguageStore users, TranslationIndex index, IDbContextFactory<JellyfinDbContext> db, ILogger<TranslatingItemRepository> logger)
    {
        _inner = inner;
        _users = users;
        _index = index;
        _db = db;
        _logger = logger;
    }

    /// <inheritdoc />
    public QueryResult<BaseItem> GetItems(InternalItemsQuery filter)
    {
        if (Plan(filter) is not { } plan || Order(filter, plan) is not { } ordered)
        {
            return _inner.GetItems(filter);
        }

        return new QueryResult<BaseItem>(filter.StartIndex, ordered.Total, Load(filter, ordered.Page));
    }

    /// <inheritdoc />
    public IReadOnlyList<BaseItem> GetItemList(InternalItemsQuery filter)
        => Plan(filter) is { } plan && Order(filter, plan) is { } ordered ? Load(filter, ordered.Page) : _inner.GetItemList(filter);

    /// <inheritdoc />
    public IReadOnlyList<Guid> GetItemIdsList(InternalItemsQuery filter)
        => Plan(filter) is { } plan && Order(filter, plan) is { } ordered ? ordered.Page : _inner.GetItemIdsList(filter);

    /// <inheritdoc />
    public int GetCount(InternalItemsQuery filter)
    {
        // sorting alone does not change the count; the A-Z filters and search do
        if (Plan(filter) is { } plan && (plan.Filters || plan.Search is not null) && Order(filter, plan) is { } ordered)
        {
            return ordered.Total;
        }

        return _inner.GetCount(filter);
    }

    /// <inheritdoc />
    public void DeleteItem(params IReadOnlyList<Guid> ids) => _inner.DeleteItem(ids);

    /// <inheritdoc />
    public void SaveItems(IReadOnlyList<BaseItem> items, CancellationToken cancellationToken) => _inner.SaveItems(items, cancellationToken);

    /// <inheritdoc />
    public void SaveImages(BaseItem item) => _inner.SaveImages(item);

    /// <inheritdoc />
    public Task ReattachUserDataAsync(BaseItem item, CancellationToken cancellationToken) => _inner.ReattachUserDataAsync(item, cancellationToken);

    /// <inheritdoc />
    public BaseItem RetrieveItem(Guid id) => _inner.RetrieveItem(id);

    /// <inheritdoc />
    public IReadOnlyList<BaseItem> GetLatestItemList(InternalItemsQuery filter, CollectionType collectionType) => _inner.GetLatestItemList(filter, collectionType);

    /// <inheritdoc />
    public IReadOnlyList<string> GetNextUpSeriesKeys(InternalItemsQuery filter, DateTime dateCutoff) => _inner.GetNextUpSeriesKeys(filter, dateCutoff);

    /// <inheritdoc />
    public void UpdateInheritedValues() => _inner.UpdateInheritedValues();

    /// <inheritdoc />
    public ItemCounts GetItemCounts(InternalItemsQuery filter) => _inner.GetItemCounts(filter);

    /// <inheritdoc />
    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetGenres(InternalItemsQuery filter) => _inner.GetGenres(filter);

    /// <inheritdoc />
    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetMusicGenres(InternalItemsQuery filter) => _inner.GetMusicGenres(filter);

    /// <inheritdoc />
    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetStudios(InternalItemsQuery filter) => _inner.GetStudios(filter);

    /// <inheritdoc />
    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetArtists(InternalItemsQuery filter) => _inner.GetArtists(filter);

    /// <inheritdoc />
    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetAlbumArtists(InternalItemsQuery filter) => _inner.GetAlbumArtists(filter);

    /// <inheritdoc />
    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetAllArtists(InternalItemsQuery filter) => _inner.GetAllArtists(filter);

    /// <inheritdoc />
    public IReadOnlyList<string> GetMusicGenreNames() => _inner.GetMusicGenreNames();

    /// <inheritdoc />
    public IReadOnlyList<string> GetStudioNames() => _inner.GetStudioNames();

    /// <inheritdoc />
    public IReadOnlyList<string> GetGenreNames() => _inner.GetGenreNames();

    /// <inheritdoc />
    public IReadOnlyList<string> GetAllArtistNames() => _inner.GetAllArtistNames();

    /// <inheritdoc />
    public Task<bool> ItemExistsAsync(Guid id) => _inner.ItemExistsAsync(id);

    /// <inheritdoc />
    public bool GetIsPlayed(User user, Guid id, bool recursive) => _inner.GetIsPlayed(user, id, recursive);

    /// <inheritdoc />
    public IReadOnlyDictionary<string, MusicArtist[]> FindArtists(IReadOnlyList<string> artistNames) => _inner.FindArtists(artistNames);

    /// <summary>What this class takes over in a query, or null when it goes straight through.</summary>
    internal QueryPlan? Plan(InternalItemsQuery filter)
    {
        if (filter.User is null || filter.EnableGroupByMetadataKey || _users.GetMetadataLanguage(filter.User.Id) is not { } language)
        {
            return null;
        }

        ItemSortBy? sortBy = filter.OrderBy.Count > 0 && filter.OrderBy[0].OrderBy is ItemSortBy.SortName or ItemSortBy.Name ? filter.OrderBy[0].OrderBy : null;
        var descending = sortBy is not null && filter.OrderBy[0].SortOrder == SortOrder.Descending;
        var filters = !string.IsNullOrWhiteSpace(filter.NameStartsWith) || !string.IsNullOrWhiteSpace(filter.NameStartsWithOrGreater) || !string.IsNullOrWhiteSpace(filter.NameLessThan);
        var search = SortNames.Clean(filter.SearchTerm);
        return sortBy is null && !filters && search is null ? null : new QueryPlan(language, sortBy, descending, filters, search);
    }

    /// <summary>The whole filtered set in the user's order, and the page asked for; null to fall back to upstream.</summary>
    internal Ordered? Order(InternalItemsQuery filter, QueryPlan plan)
    {
        var saved = new Saved(filter);
        List<Guid> ids;
        try
        {
            filter.StartIndex = null;
            filter.Limit = null;
            filter.NameStartsWith = null;
            filter.NameStartsWithOrGreater = null;
            filter.NameLessThan = null;
            ids = _inner.GetItemIdsList(filter).ToList();
            if (plan.Search is not null)
            {
                // the library's titles matched above; now the user's, through upstream so access rules still apply
                filter.SearchTerm = null;
                var translated = _index.Search(plan.Language, plan.Search);
                if (saved.ItemIds is { Length: > 0 } only)
                {
                    translated = translated.Intersect(only).ToArray();
                }

                if (translated.Count > 0)
                {
                    var known = ids.ToHashSet();
                    filter.ItemIds = translated.Where(id => !known.Contains(id)).ToArray();
                    if (filter.ItemIds.Length > 0)
                    {
                        ids.AddRange(_inner.GetItemIdsList(filter));
                    }
                }
            }
        }
        finally
        {
            saved.Restore(filter);
        }

        if (ids.Count > MaxIds)
        {
            _logger.LogInformation("{Count} items is too many to order in {Language}; library order used", ids.Count, plan.Language);
            return null;
        }

        var keys = Keys(ids, plan.Language);
        IEnumerable<Guid> result = ids;
        if (plan.Filters)
        {
            var startsWith = saved.NameStartsWith?.ToLowerInvariant();
            var orGreater = saved.NameStartsWithOrGreater?.ToLowerInvariant();
            var lessThan = saved.NameLessThan?.ToLowerInvariant();
            result = result.Where(id =>
            {
                var key = keys[id].SortName;
                return (string.IsNullOrWhiteSpace(startsWith) || key.StartsWith(startsWith, StringComparison.Ordinal))
                    && (string.IsNullOrWhiteSpace(orGreater) || string.CompareOrdinal(key, orGreater) >= 0)
                    && (string.IsNullOrWhiteSpace(lessThan) || string.CompareOrdinal(key, lessThan) < 0);
            });
        }

        // stable sorts: upstream's order (the secondary sort keys) survives among equal keys
        IOrderedEnumerable<Guid>? sorted = null;
        if (plan.Search is { } term)
        {
            sorted = result.OrderBy(id => Relevance(keys[id].CleanName, term));
        }

        if (plan.SortBy is { } sortBy)
        {
            Func<Guid, string> key = sortBy == ItemSortBy.Name ? id => keys[id].CleanName : id => keys[id].SortName;
            sorted = sorted is null
                ? (plan.Descending ? result.OrderByDescending(key, StringComparer.Ordinal) : result.OrderBy(key, StringComparer.Ordinal))
                : (plan.Descending ? sorted.ThenByDescending(key, StringComparer.Ordinal) : sorted.ThenBy(key, StringComparer.Ordinal));
        }

        var all = (sorted ?? result).ToList();
        var page = all.Skip(saved.StartIndex ?? 0);
        if (saved.Limit is { } limit)
        {
            page = page.Take(limit);
        }

        return new Ordered(all.Count, page.ToArray());
    }

    private static int Relevance(string name, string term)
        => name == term ? 0 : name.StartsWith(term, StringComparison.Ordinal) ? 1 : name.Contains(term, StringComparison.Ordinal) ? 2 : 3;

    /// <summary>The sort key and search name each id shows in a language: the translation, else the library's.</summary>
    private Dictionary<Guid, (string SortName, string CleanName)> Keys(List<Guid> ids, string language)
    {
        using var context = _db.CreateDbContext();
        var library = context.BaseItems.AsNoTracking()
            .Where(e => ids.Contains(e.Id))
            .Select(e => new { e.Id, e.SortName, e.CleanName, e.ForcedSortName })
            .ToDictionary(e => e.Id);
        var keys = new Dictionary<Guid, (string, string)>(ids.Count);
        foreach (var id in ids)
        {
            library.TryGetValue(id, out var lib);
            var t = _index.Get(language, id);
            var forced = !string.IsNullOrEmpty(lib?.ForcedSortName);
            keys[id] = (
                (forced ? null : t?.SortName) ?? lib?.SortName ?? string.Empty,
                t?.CleanName ?? lib?.CleanName ?? string.Empty);
        }

        return keys;
    }

    private IReadOnlyList<BaseItem> Load(InternalItemsQuery filter, IReadOnlyList<Guid> page)
    {
        if (page.Count == 0)
        {
            return [];
        }

        var items = _inner.GetItemList(new InternalItemsQuery { ItemIds = page.ToArray(), DtoOptions = filter.DtoOptions, SkipDeserialization = filter.SkipDeserialization })
            .ToDictionary(i => i.Id);
        return page.Where(items.ContainsKey).Select(id => items[id]).ToArray();
    }

    /// <summary>What <see cref="TranslatingItemRepository"/> takes over in a query.</summary>
    /// <param name="Language">The language the user reads.</param>
    /// <param name="SortBy">The name sort asked for, or null.</param>
    /// <param name="Descending">Whether that sort is descending.</param>
    /// <param name="Filters">Whether an A–Z filter is set.</param>
    /// <param name="Search">The cleaned search term, or null.</param>
    internal sealed record QueryPlan(string Language, ItemSortBy? SortBy, bool Descending, bool Filters, string? Search);

    /// <summary>The ordered set: its size and the page asked for.</summary>
    /// <param name="Total">The number of items in the whole set.</param>
    /// <param name="Page">The ids of the page, in order.</param>
    internal sealed record Ordered(int Total, IReadOnlyList<Guid> Page);

    /// <summary>The fields of the query this class changes while it asks upstream, put back afterwards.</summary>
    private sealed class Saved
    {
        public Saved(InternalItemsQuery filter)
        {
            StartIndex = filter.StartIndex;
            Limit = filter.Limit;
            NameStartsWith = filter.NameStartsWith;
            NameStartsWithOrGreater = filter.NameStartsWithOrGreater;
            NameLessThan = filter.NameLessThan;
            SearchTerm = filter.SearchTerm;
            ItemIds = filter.ItemIds;
        }

        public int? StartIndex { get; }

        public int? Limit { get; }

        public string? NameStartsWith { get; }

        public string? NameStartsWithOrGreater { get; }

        public string? NameLessThan { get; }

        public string? SearchTerm { get; }

        public Guid[] ItemIds { get; }

        public void Restore(InternalItemsQuery filter)
        {
            filter.StartIndex = StartIndex;
            filter.Limit = Limit;
            filter.NameStartsWith = NameStartsWith;
            filter.NameStartsWithOrGreater = NameStartsWithOrGreater;
            filter.NameLessThan = NameLessThan;
            filter.SearchTerm = SearchTerm;
            filter.ItemIds = ItemIds;
        }
    }
}
