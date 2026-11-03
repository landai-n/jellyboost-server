using System;

namespace Jellyboost.Data.Entities.Discover;

/// <summary>One entry of the last Netflix Top 10 snapshot.</summary>
public class DiscoverTop10Entry
{
    /// <summary>Gets or sets the position in the snapshot (0-based, keeps the original order).</summary>
    public int Position { get; set; }

    /// <summary>Gets or sets <c>movie</c> or <c>tv</c>.</summary>
    public string MediaType { get; set; } = "movie";

    /// <summary>Gets or sets the rank, 1-based.</summary>
    public int Rank { get; set; }

    /// <summary>Gets or sets the show title.</summary>
    public string ShowTitle { get; set; } = string.Empty;

    /// <summary>Gets or sets the season title.</summary>
    public string? SeasonTitle { get; set; }

    /// <summary>Gets or sets the matched TMDB id.</summary>
    public int? TmdbId { get; set; }
}
