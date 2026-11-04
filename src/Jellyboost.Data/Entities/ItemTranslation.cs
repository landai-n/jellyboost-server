using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// The metadata of a movie, series, season or episode in a language other than its library's, from TMDB. One row per item and
/// wanted language, also when TMDB has nothing (the fields are then null), so the fetcher does not ask again on every pass. A
/// null field falls back to the library text.
/// </summary>
public class ItemTranslation
{
    /// <summary>Gets or sets the item.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the wanted language, as people chose it (<c>en</c>, <c>pt-BR</c>).</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets the TMDB tag the text came from (<c>en-US</c>); null when TMDB had nothing.</summary>
    public string? Variant { get; set; }

    /// <summary>Gets or sets the title.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the overview.</summary>
    public string? Overview { get; set; }

    /// <summary>Gets or sets the tagline.</summary>
    public string? Tagline { get; set; }

    /// <summary>Gets or sets the sort key of <see cref="Name"/>, built like Jellyfin's SortName with the language's articles removed.</summary>
    public string? SortName { get; set; }

    /// <summary>Gets or sets <see cref="Name"/> cleaned like Jellyfin's CleanName (lower case, no diacritics), for search.</summary>
    public string? CleanName { get; set; }

    /// <summary>Gets or sets when TMDB was asked (UTC).</summary>
    public DateTime FetchedAt { get; set; }
}
