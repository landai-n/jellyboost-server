using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// A movie, a series or a season that the automatic pruning must never delete ("Keep forever"). One row per title, for everybody.
/// It does not stop archiving: only deletion.
/// </summary>
public class PruneKeepForever
{
    /// <summary>Gets or sets the movie, series or season id.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets <c>movie</c>, <c>series</c> or <c>season</c>.</summary>
    public string Kind { get; set; } = "movie";

    /// <summary>Gets or sets the title as it was when the flag was set (a season: "Series S01").</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets who set it.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the name of that user, as it was then.</summary>
    public string? UserName { get; set; }

    /// <summary>Gets or sets when it was set (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Gets or sets when it was released, or null while it is kept (the row stays as the audit trail) (UTC).</summary>
    public DateTime? RemovedAt { get; set; }

    /// <summary>Gets or sets who released it.</summary>
    public Guid? RemovedBy { get; set; }

    /// <summary>Gets or sets the name of that user, as it was then.</summary>
    public string? RemovedByName { get; set; }
}
