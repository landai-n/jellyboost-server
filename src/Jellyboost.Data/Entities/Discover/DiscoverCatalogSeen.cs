namespace Jellyboost.Data.Entities.Discover;

/// <summary>When a title was first seen in a catalogue.</summary>
public class DiscoverCatalogSeen
{
    /// <summary>Gets or sets the catalogue key: <c>"8:movie"</c>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the TMDB id.</summary>
    public int TmdbId { get; set; }

    /// <summary>Gets or sets the first-seen date (<c>yyyy-MM-dd</c>); null for titles of the baseline snapshot.</summary>
    public string? FirstSeen { get; set; }
}
