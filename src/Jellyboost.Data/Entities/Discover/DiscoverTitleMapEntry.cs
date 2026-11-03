namespace Jellyboost.Data.Entities.Discover;

/// <summary>Netflix title matched to a TMDB id.</summary>
public class DiscoverTitleMapEntry
{
    /// <summary>Gets or sets the key: <c>"movie|normalized title"</c>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the TMDB id.</summary>
    public int TmdbId { get; set; }
}
