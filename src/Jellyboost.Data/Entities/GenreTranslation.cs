using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// The name of a TMDB genre in one language (<c>/genre/{movie,tv}/list?language=</c>). Fetched for the languages people read
/// and for the library languages, so a genre name stored in the library can be matched to its TMDB id and shown in another
/// language.
/// </summary>
public class GenreTranslation
{
    /// <summary>Gets or sets <c>movie</c> or <c>tv</c> (TMDB keeps two lists; some ids are in both).</summary>
    public string MediaType { get; set; } = string.Empty;

    /// <summary>Gets or sets the TMDB genre id.</summary>
    public int TmdbId { get; set; }

    /// <summary>Gets or sets the language the list was asked in (<c>en</c>, <c>pt-BR</c>).</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets the genre name in that language.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets when TMDB was asked (UTC).</summary>
    public DateTime FetchedAt { get; set; }
}
