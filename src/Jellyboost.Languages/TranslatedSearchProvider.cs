using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;

namespace Jellyboost.Languages;

/// <summary>
/// Search for someone who reads another language than the library's: the titles they see match as well as the library's.
/// Jellyfin 12.x finds search candidates through search providers that query the database directly, so the search that
/// <see cref="TranslatingItemRepository"/> does on a query's search term no longer runs by itself. This provider asks the
/// library for the ids with the search term (which reaches that repository, with every access rule applied) and gives them
/// back in its relevance order. Jellyfin uses an external provider's results in place of its own, which is why the
/// library's titles are part of them; for everybody reading the library language this provider stays out of the way.
/// </summary>
public sealed class TranslatedSearchProvider : IExternalSearchProvider
{
    private const int DefaultLimit = 100;

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly UserLanguageStore _languages;

    /// <summary>Initializes a new instance of the <see cref="TranslatedSearchProvider"/> class.</summary>
    /// <param name="library">The library.</param>
    /// <param name="users">The users.</param>
    /// <param name="languages">The languages people read.</param>
    public TranslatedSearchProvider(ILibraryManager library, IUserManager users, UserLanguageStore languages)
    {
        _library = library;
        _users = users;
        _languages = languages;
    }

    /// <inheritdoc />
    public string Name => "Jellyboost translated titles";

    /// <inheritdoc />
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    /// <inheritdoc />
    public int Priority => 50;

    /// <inheritdoc />
    public bool CanSearch(SearchProviderQuery query)
        => query.UserId is { } userId && !userId.Equals(Guid.Empty) && _languages.GetMetadataLanguage(userId) is not null;

    /// <inheritdoc />
    public IAsyncEnumerable<SearchResult> SearchAsync(SearchProviderQuery query, CancellationToken cancellationToken)
        => Search(query).ToAsyncEnumerable();

    /// <inheritdoc />
    Task<IReadOnlyList<SearchResult>> ISearchProvider.SearchAsync(SearchProviderQuery query, CancellationToken cancellationToken)
        => Task.FromResult(Search(query));

    /// <summary>The library's and the reader's titles that match, in relevance order: scores fall from 100 with the rank.</summary>
    private IReadOnlyList<SearchResult> Search(SearchProviderQuery query)
    {
        if (query.UserId is not { } userId || _users.GetUserById(userId) is not { } user)
        {
            return [];
        }

        var ids = _library.GetItemIds(new InternalItemsQuery(user)
        {
            SearchTerm = query.SearchTerm,
            IncludeItemTypes = query.IncludeItemTypes,
            ExcludeItemTypes = query.ExcludeItemTypes,
            MediaTypes = query.MediaTypes,
            ParentId = query.ParentId ?? Guid.Empty,
            IncludeItemsByName = query.ParentId is null,
            Recursive = true,
            Limit = query.Limit ?? DefaultLimit,
        });

        return ids.Select((id, rank) => new SearchResult(id, 100f * (ids.Count - rank) / ids.Count)).ToList();
    }
}
