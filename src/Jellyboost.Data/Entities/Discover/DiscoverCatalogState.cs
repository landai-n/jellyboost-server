namespace Jellyboost.Data.Entities.Discover;

/// <summary>State of the catalogue snapshots. A single row, <see cref="Id"/> = 1.</summary>
public class DiscoverCatalogState
{
    /// <summary>Gets or sets the row id (always 1).</summary>
    public int Id { get; set; } = 1;

    /// <summary>Gets or sets the date of the last complete snapshot run (<c>yyyy-MM-dd</c>).</summary>
    public string? LastRun { get; set; }
}
