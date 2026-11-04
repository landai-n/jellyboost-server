using MediaBrowser.Controller.Dto;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyboost.Languages.Images;

/// <summary>
/// Puts the tags of the images in a person's metadata language into a DTO, in place of the library images' tags: the item's
/// own poster, logo and thumb, and the series and parent images an episode or a season shows. Clients build
/// <c>/Items/{id}/Images/{type}?tag=</c> from these tags, and the image endpoint serves the language file for them. Called by
/// <see cref="TranslatingDtoService"/>; backdrops stay shared.
/// </summary>
public sealed class LanguageImageTags
{
    private static readonly ImageType[] OwnTypes = [ImageType.Primary, ImageType.Logo, ImageType.Thumb];

    private readonly LanguageImageIndex _index;

    /// <summary>Initializes a new instance of the <see cref="LanguageImageTags"/> class.</summary>
    /// <param name="index">The per-language images.</param>
    public LanguageImageTags(LanguageImageIndex index)
    {
        _index = index;
    }

    /// <summary>Replaces the image tags of a DTO by those of the images in <paramref name="language"/>, where there are some.</summary>
    /// <param name="dto">The DTO.</param>
    /// <param name="options">The DTO options (which image types were asked for).</param>
    /// <param name="language">The person's metadata language, not the item's library language.</param>
    public void Apply(BaseItemDto dto, DtoOptions options, string language)
    {
        foreach (var type in OwnTypes)
        {
            var asked = dto.ImageTags?.ContainsKey(type) == true || options.GetImageLimit(type) > 0;
            if (asked && Swap(dto, dto.Id, type, language) is { } tag)
            {
                dto.ImageTags ??= [];
                dto.ImageTags[type] = tag;
            }
        }

        if (dto.SeriesId is { } seriesId)
        {
            dto.SeriesPrimaryImageTag = Swap(dto, seriesId, ImageType.Primary, language, dto.SeriesPrimaryImageTag);
            dto.SeriesThumbImageTag = Swap(dto, seriesId, ImageType.Thumb, language, dto.SeriesThumbImageTag);
        }

        if (dto.ParentLogoItemId is { } logoParent)
        {
            dto.ParentLogoImageTag = Swap(dto, logoParent, ImageType.Logo, language, dto.ParentLogoImageTag);
        }

        if (dto.ParentThumbItemId is { } thumbParent)
        {
            dto.ParentThumbImageTag = Swap(dto, thumbParent, ImageType.Thumb, language, dto.ParentThumbImageTag);
        }

        if (dto.ParentPrimaryImageItemId is { } primaryParent)
        {
            dto.ParentPrimaryImageTag = Swap(dto, primaryParent, ImageType.Primary, language, dto.ParentPrimaryImageTag);
        }
    }

    /// <summary>Gets the tag of a parent's image in a language, when the DTO shows that parent's library image.</summary>
    private string? Swap(BaseItemDto dto, Guid itemId, ImageType type, string language, string? current)
        => current is null ? null : Swap(dto, itemId, type, language) ?? current;

    /// <summary>Gets the tag of an image in a language (and puts its blurhash in the DTO), or null for none.</summary>
    private string? Swap(BaseItemDto dto, Guid itemId, ImageType type, string language)
    {
        if (_index.GetImage(itemId, language, type) is not { } row)
        {
            return null;
        }

        if (row.BlurHash is { } hash)
        {
            dto.ImageBlurHashes ??= [];
            if (!dto.ImageBlurHashes.TryGetValue(type, out var hashes))
            {
                hashes = [];
                dto.ImageBlurHashes[type] = hashes;
            }

            hashes[row.Tag!] = hash;
        }

        return row.Tag;
    }
}
