using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// An image of a movie, series or season in a language other than its library's (a poster, logo or thumb with text on it),
/// downloaded from TMDB. One row per item, wanted language and image type, also when TMDB has none in that language
/// (<see cref="Path"/> is then null), so the fetcher does not ask again on every pass. No row, or no path: the library image.
/// </summary>
public class ItemLanguageImage
{
    /// <summary>Gets or sets the item.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the wanted language, as people chose it (<c>en</c>, <c>pt-BR</c>).</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets the image type (Jellyfin's <c>ImageType</c>: 0 primary, 5 thumb, 2 logo...).</summary>
    public int ImageType { get; set; }

    /// <summary>Gets or sets TMDB's file path of the image (<c>/abc.jpg</c>); null when TMDB has none in that language.</summary>
    public string? SourcePath { get; set; }

    /// <summary>Gets or sets the downloaded file; null when TMDB has none in that language.</summary>
    public string? Path { get; set; }

    /// <summary>Gets or sets the image tag sent to clients (<c>jbl{language}_{hash}</c>).</summary>
    public string? Tag { get; set; }

    /// <summary>Gets or sets the width in pixels.</summary>
    public int Width { get; set; }

    /// <summary>Gets or sets the height in pixels.</summary>
    public int Height { get; set; }

    /// <summary>Gets or sets the blurhash, when the server could compute it.</summary>
    public string? BlurHash { get; set; }

    /// <summary>Gets or sets when the file was downloaded (UTC): the image's date for the image cache.</summary>
    public DateTime? DownloadedAt { get; set; }

    /// <summary>Gets or sets when TMDB was asked (UTC).</summary>
    public DateTime FetchedAt { get; set; }
}
