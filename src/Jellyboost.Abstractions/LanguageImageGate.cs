using System;
using MediaBrowser.Model.Entities;

namespace Jellyboost.Abstractions;

/// <summary>A downloaded image of an item in one language, as the image endpoint serves it.</summary>
/// <param name="Path">The file.</param>
/// <param name="DateModified">The image's date (UTC), part of the image cache key.</param>
/// <param name="Width">The width in pixels, or 0 when unknown.</param>
/// <param name="Height">The height in pixels, or 0 when unknown.</param>
public sealed record LanguageImageFile(string Path, DateTime DateModified, int Width, int Height);

/// <summary>Finds the image of an item in a language from the tag Jellyboost put in the item's DTO.</summary>
public interface ILanguageImageSource
{
    /// <summary>Finds the image a tag names.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="type">The image type.</param>
    /// <param name="tag">The tag, starting with <see cref="LanguageImageGate.TagPrefix"/>.</param>
    /// <returns>The image, or null for an unknown or stale tag.</returns>
    LanguageImageFile? Find(Guid itemId, ImageType type, string tag);
}

/// <summary>
/// Static entry point used by the Jellyboost hook in upstream's <c>ImageController</c>: a request whose tag starts with
/// <see cref="TagPrefix"/> gets the image in the person's metadata language instead of the library image. Jellyboost.Languages
/// sets <see cref="Current"/> at startup. Unknown or stale tags, other tags, and no source: upstream behaviour.
/// </summary>
public static class LanguageImageGate
{
    /// <summary>The prefix of the tags of per-language images.</summary>
    public const string TagPrefix = "jbl";

    /// <summary>Gets or sets the source answering the hook; null while Jellyboost.Languages is not running.</summary>
    public static ILanguageImageSource? Current { get; set; }

    /// <summary>Finds the per-language image a request asks for. Never throws.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="type">The image type.</param>
    /// <param name="imageIndex">The image index (per-language images are index 0).</param>
    /// <param name="tag">The tag of the request, if any.</param>
    /// <returns>The image, or null for the library image.</returns>
    public static LanguageImageFile? Find(Guid itemId, ImageType type, int? imageIndex, string? tag)
    {
        if ((imageIndex ?? 0) != 0 || tag is null || !tag.StartsWith(TagPrefix, StringComparison.Ordinal) || Current is not { } source)
        {
            return null;
        }

        try
        {
            return source.Find(itemId, type, tag);
        }
        catch (Exception)
        {
            // the library image is always a fine answer
            return null;
        }
    }
}
