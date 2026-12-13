using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;

namespace Jellyboost.Languages;

/// <summary>
/// Wraps upstream's <see cref="IItemCountService"/> so that the number of items matches the list
/// <see cref="TranslatingItemRepository"/> returns: an A–Z filter or a search on the titles someone reads changes how many
/// items there are, sorting alone does not. Every other count goes straight through.
/// </summary>
public sealed class TranslatingItemCountService : IItemCountService
{
    private readonly IItemCountService _inner;
    private readonly TranslatingItemRepository _items;

    /// <summary>Initializes a new instance of the <see cref="TranslatingItemCountService"/> class.</summary>
    /// <param name="inner">Upstream's count service.</param>
    /// <param name="items">The translating repository, which knows the ordered set.</param>
    public TranslatingItemCountService(IItemCountService inner, TranslatingItemRepository items)
    {
        _inner = inner;
        _items = items;
    }

    /// <inheritdoc />
    public int GetCount(InternalItemsQuery filter)
        => _items.TranslatedCount(filter) ?? _inner.GetCount(filter);

    /// <inheritdoc />
    public ItemCounts GetItemCounts(InternalItemsQuery filter) => _inner.GetItemCounts(filter);

    /// <inheritdoc />
    public ItemCounts GetItemCountsForNameItem(BaseItemKind kind, Guid id, BaseItemKind[] relatedItemKinds, InternalItemsQuery accessFilter)
        => _inner.GetItemCountsForNameItem(kind, id, relatedItemKinds, accessFilter);

    /// <inheritdoc />
    public Dictionary<Guid, ItemCounts> GetItemCountsForNameItems(BaseItemKind kind, IReadOnlyList<Guid> ids, BaseItemKind[] relatedItemKinds, InternalItemsQuery accessFilter)
        => _inner.GetItemCountsForNameItems(kind, ids, relatedItemKinds, accessFilter);

    /// <inheritdoc />
    public int GetPlayedCount(InternalItemsQuery filter, Guid ancestorId) => _inner.GetPlayedCount(filter, ancestorId);

    /// <inheritdoc />
    public int GetTotalCount(InternalItemsQuery filter, Guid ancestorId) => _inner.GetTotalCount(filter, ancestorId);

    /// <inheritdoc />
    public (int Played, int Total) GetPlayedAndTotalCount(InternalItemsQuery filter, Guid ancestorId)
        => _inner.GetPlayedAndTotalCount(filter, ancestorId);

    /// <inheritdoc />
    public (int Played, int Total) GetPlayedAndTotalCountFromLinkedChildren(InternalItemsQuery filter, Guid parentId)
        => _inner.GetPlayedAndTotalCountFromLinkedChildren(filter, parentId);

    /// <inheritdoc />
    public Dictionary<Guid, (int Played, int Total)> GetPlayedAndTotalCountBatch(IReadOnlyList<Guid> folderIds, User user)
        => _inner.GetPlayedAndTotalCountBatch(folderIds, user);

    /// <inheritdoc />
    public Dictionary<Guid, int> GetChildCountBatch(IReadOnlyList<Guid> parentIds, User? user)
        => _inner.GetChildCountBatch(parentIds, user);
}
