using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;

namespace Jellyboost.Trailers;

/// <summary>
/// Wraps upstream's <see cref="IDtoService"/>: a movie or series sent to someone lists its trailers in that person's language first
/// (TMDB's choice for the language, then the item's own list), so the trailer button and the previews of every client play them.
/// Items whose trailers were never ranked keep their list.
/// </summary>
public sealed class TrailerOrderingDtoService : IDtoService
{
    private readonly IDtoService _inner;
    private readonly TrailerStore _store;
    private readonly TrailerLanguages _languages;

    /// <summary>Initializes a new instance of the <see cref="TrailerOrderingDtoService"/> class.</summary>
    /// <param name="inner">The upstream service.</param>
    /// <param name="store">The trailer store (its index is kept in memory).</param>
    /// <param name="languages">The language each person gets trailers in.</param>
    public TrailerOrderingDtoService(IDtoService inner, TrailerStore store, TrailerLanguages languages)
    {
        _inner = inner;
        _store = store;
        _languages = languages;
    }

    /// <summary>The trailers of an item in the order someone reading a language gets them.</summary>
    /// <param name="trailers">The item's own trailers.</param>
    /// <param name="index">What is known of its trailers.</param>
    /// <param name="language">The two-letter language.</param>
    /// <returns>The trailers.</returns>
    public static IReadOnlyCollection<MediaUrl> Order(IReadOnlyCollection<MediaUrl> trailers, TrailerIndex index, string language)
    {
        var chosen = index.CandidatesFor(language);
        var own = trailers.Select(t => (Id: YouTube.VideoId(t.Url), Trailer: t)).ToList();
        var first = chosen.Select(v => own.FirstOrDefault(o => o.Id == v).Trailer
            ?? new MediaUrl { Url = YouTube.WatchUrl(v), Name = index.Names.GetValueOrDefault(v) });
        return first.Concat(own.Where(o => o.Id is null || !chosen.Contains(o.Id, StringComparer.Ordinal)).Select(o => o.Trailer)).ToArray();
    }

    /// <inheritdoc />
    public double? GetPrimaryImageAspectRatio(BaseItem item) => _inner.GetPrimaryImageAspectRatio(item);

    /// <inheritdoc />
    public BaseItemDto GetBaseItemDto(BaseItem item, DtoOptions options, User? user = null, BaseItem? owner = null)
    {
        var dto = _inner.GetBaseItemDto(item, options, user, owner);
        Apply(dto, item, options, user);
        return dto;
    }

    /// <inheritdoc />
    public IReadOnlyList<BaseItemDto> GetBaseItemDtos(IReadOnlyList<BaseItem> items, DtoOptions options, User? user = null, BaseItem? owner = null, bool skipVisibilityCheck = false)
    {
        var dtos = _inner.GetBaseItemDtos(items, options, user, owner, skipVisibilityCheck);
        if (dtos.Count == items.Count)
        {
            for (var i = 0; i < dtos.Count; i++)
            {
                Apply(dtos[i], items[i], options, user);
            }
        }

        return dtos;
    }

    /// <inheritdoc />
    public BaseItemDto GetItemByNameDto(BaseItem item, DtoOptions options, List<BaseItem>? taggedItems, User? user = null)
        => _inner.GetItemByNameDto(item, options, taggedItems, user);

    private void Apply(BaseItemDto dto, BaseItem item, DtoOptions options, User? user)
    {
        if (!TrailerService.Previewed(item) || dto.RemoteTrailers is null || !options.ContainsField(ItemFields.RemoteTrailers)
            || _store.Read(item.Id) is not { Source: TrailerIndex.FromTmdb } index)
        {
            return;
        }

        dto.RemoteTrailers = Order(dto.RemoteTrailers, index, _languages.For(user, item));
    }
}
