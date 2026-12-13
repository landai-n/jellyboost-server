using Jellyboost.Languages.Images;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;

namespace Jellyboost.Languages;

/// <summary>
/// Wraps upstream's <see cref="IDtoService"/>: an item sent to someone who reads another language than its library's gets its
/// title, overview, tagline, sort name, series name, season name and genres in that language, where TMDB has them. Only the
/// fields the request asked for are replaced; each falls back to the library text on its own. A season Jellyfin named "Season N"
/// itself is named again in the reader's language when TMDB has no name for it. Genre items (<c>/Genres</c>) get the TMDB name
/// of the genre. <c>OriginalTitle</c> never changes.
/// </summary>
public sealed class TranslatingDtoService : IDtoService
{
    private readonly IDtoService _inner;
    private readonly UserLanguageStore _users;
    private readonly TranslationIndex _index;
    private readonly GenreIndex _genres;
    private readonly SeasonNames _seasons;
    private readonly LanguageImageTags _images;

    /// <summary>Initializes a new instance of the <see cref="TranslatingDtoService"/> class.</summary>
    /// <param name="inner">Upstream's DTO service.</param>
    /// <param name="users">The languages people read.</param>
    /// <param name="index">The translations.</param>
    /// <param name="genres">The genre names.</param>
    /// <param name="seasons">The generated season names.</param>
    /// <param name="images">The images in other languages.</param>
    public TranslatingDtoService(IDtoService inner, UserLanguageStore users, TranslationIndex index, GenreIndex genres, SeasonNames seasons, LanguageImageTags images)
    {
        _inner = inner;
        _users = users;
        _index = index;
        _genres = genres;
        _seasons = seasons;
        _images = images;
    }

    /// <inheritdoc />
    public double? GetPrimaryImageAspectRatio(BaseItem item) => _inner.GetPrimaryImageAspectRatio(item);

    /// <inheritdoc />
    public BaseItemDto GetBaseItemDto(BaseItem item, DtoOptions options, User? user = null, BaseItem? owner = null)
    {
        var dto = _inner.GetBaseItemDto(item, options, user, owner);
        if (LanguageOf(user) is { } language)
        {
            Translate(dto, item, options, language);
        }

        return dto;
    }

    /// <inheritdoc />
    public IReadOnlyList<BaseItemDto> GetBaseItemDtos(IReadOnlyList<BaseItem> items, DtoOptions options, User? user = null, BaseItem? owner = null, bool skipVisibilityCheck = false)
    {
        var dtos = _inner.GetBaseItemDtos(items, options, user, owner, skipVisibilityCheck);
        if (LanguageOf(user) is { } language && dtos.Count == items.Count)
        {
            for (var i = 0; i < dtos.Count; i++)
            {
                Translate(dtos[i], items[i], options, language);
            }
        }

        return dtos;
    }

    /// <inheritdoc />
    public BaseItemDto GetItemByNameDto(BaseItem item, DtoOptions options, List<BaseItem>? taggedItems, User? user = null)
    {
        var dto = _inner.GetItemByNameDto(item, options, taggedItems, user);
        if (item is Genre && LanguageOf(user) is { } language)
        {
            TranslateGenreItem(dto, item, language);
        }

        return dto;
    }

    private string? LanguageOf(User? user) => user is null ? null : _users.GetMetadataLanguage(user.Id);

    private void Translate(BaseItemDto dto, BaseItem item, DtoOptions options, string language)
    {
        if (item is Genre)
        {
            TranslateGenreItem(dto, item, language);
            return;
        }

        var libraryLanguage = item.GetPreferredMetadataLanguage();
        if (LanguageTags.SameLanguage(language, libraryLanguage))
        {
            return;
        }

        TranslateGenres(dto, item, libraryLanguage, language);
        _images.Apply(dto, options, language); // posters, logos and thumbs in that language

        if (_index.Get(language, item.Id) is { } own)
        {
            // a recording shows its series as Name (DtoService): leave that one alone
            if (own.Name is not null && dto.EpisodeTitle is null)
            {
                dto.Name = own.Name;
            }

            if (own.Overview is not null && options.ContainsField(ItemFields.Overview))
            {
                dto.Overview = own.Overview;
            }

            if (own.Tagline is not null && options.ContainsField(ItemFields.Taglines))
            {
                dto.Taglines = [own.Tagline];
            }

            if (own.SortName is not null && options.ContainsField(ItemFields.SortName) && string.IsNullOrEmpty(item.ForcedSortName))
            {
                dto.SortName = own.SortName;
            }
        }

        if (item is Season && _index.Get(language, item.Id)?.Name is null && dto.EpisodeTitle is null
            && _seasons.Translate(item.Name, item.IndexNumber, language) is { } generated)
        {
            dto.Name = generated;
        }

        if (dto.SeriesName is not null && dto.SeriesId is { } seriesId && _index.Get(language, seriesId)?.Name is { } seriesName)
        {
            dto.SeriesName = seriesName;
        }

        if (dto.SeasonName is not null)
        {
            if (dto.SeasonId is { } seasonId && _index.Get(language, seasonId)?.Name is { } seasonName)
            {
                dto.SeasonName = seasonName;
            }
            else if (_seasons.Translate(dto.SeasonName, dto.ParentIndexNumber, language) is { } generatedSeason)
            {
                dto.SeasonName = generatedSeason;
            }
        }
    }

    /// <summary>Genre names of an item: the ones TMDB knows, in the reader's language; the ids (links) stay.</summary>
    private void TranslateGenres(BaseItemDto dto, BaseItem item, string? libraryLanguage, string language)
    {
        var mediaType = GenreIndex.MediaTypeOf(item is Series or Season or Episode);
        if (dto.Genres is { Length: > 0 } genres)
        {
            dto.Genres = genres.Select(g => _genres.Translate(g, language, mediaType, libraryLanguage) ?? g).ToArray();
        }

        if (dto.GenreItems is { Length: > 0 } items)
        {
            foreach (var pair in items)
            {
                pair.Name = _genres.Translate(pair.Name, language, mediaType, libraryLanguage) ?? pair.Name;
            }
        }
    }

    /// <summary>A genre on its own (<c>/Genres</c>): shared by every library, so its name is looked up in every TMDB list.</summary>
    private void TranslateGenreItem(BaseItemDto dto, BaseItem item, string language)
    {
        if (dto.Name is { } name && _genres.Translate(name, language, null, item.GetPreferredMetadataLanguage()) is { } translated)
        {
            dto.Name = translated;
        }
    }
}
