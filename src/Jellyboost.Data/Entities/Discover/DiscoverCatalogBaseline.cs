namespace Jellyboost.Data.Entities.Discover;

/// <summary>Baseline snapshot date of one catalogue.</summary>
public class DiscoverCatalogBaseline
{
    /// <summary>Gets or sets the catalogue key: <c>"8:movie"</c>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the date of the baseline snapshot (<c>yyyy-MM-dd</c>).</summary>
    public string Date { get; set; } = string.Empty;
}
