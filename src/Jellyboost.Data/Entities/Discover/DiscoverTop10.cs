using System;

namespace Jellyboost.Data.Entities.Discover;

/// <summary>Header of the last Netflix Top 10 snapshot. A single row, <see cref="Id"/> = 1.</summary>
public class DiscoverTop10
{
    /// <summary>Gets or sets the row id (always 1).</summary>
    public int Id { get; set; } = 1;

    /// <summary>Gets or sets the region.</summary>
    public string Region { get; set; } = string.Empty;

    /// <summary>Gets or sets the Top 10 week (<c>yyyy-MM-dd</c>).</summary>
    public string Week { get; set; } = string.Empty;

    /// <summary>Gets or sets when the snapshot was fetched (UTC).</summary>
    public DateTime FetchedAt { get; set; }
}
