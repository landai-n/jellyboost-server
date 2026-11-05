using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// A movie or a season announced as "Leaving Jellyboost soon" by the automatic pruning, with what became of it. Pending rows are
/// the notices people see; the other rows are the audit log (pruned, kept, withdrawn).
/// </summary>
public class PruneNotice
{
    /// <summary>State: announced; will be pruned on <see cref="PruneAt"/> unless something changes.</summary>
    public const string Pending = "pending";

    /// <summary>State: a user (or an administrator) kept it.</summary>
    public const string Kept = "kept";

    /// <summary>State: deleted.</summary>
    public const string Pruned = "pruned";

    /// <summary>State: withdrawn by the server (space recovered, somebody started watching it, the title is gone).</summary>
    public const string CancelledBySystem = "cancelled-by-system";

    /// <summary>Gets or sets the notice id.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets <c>movie</c> or <c>season</c>.</summary>
    public string Kind { get; set; } = "movie";

    /// <summary>Gets or sets the movie or season id.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the series of a season.</summary>
    public Guid? SeriesId { get; set; }

    /// <summary>Gets or sets the title as announced (a season: "Series S01").</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the size of its files in bytes when it was announced.</summary>
    public long Bytes { get; set; }

    /// <summary>Gets or sets when it was announced (UTC).</summary>
    public DateTime AnnouncedAt { get; set; }

    /// <summary>Gets or sets when it will be pruned (UTC).</summary>
    public DateTime PruneAt { get; set; }

    /// <summary>Gets or sets the state, one of the constants of this class.</summary>
    public string State { get; set; } = Pending;

    /// <summary>Gets or sets when the state last changed away from pending (UTC).</summary>
    public DateTime? ResolvedAt { get; set; }

    /// <summary>Gets or sets who kept it.</summary>
    public Guid? ResolvedBy { get; set; }

    /// <summary>Gets or sets the name of that user, as it was then.</summary>
    public string? ResolvedByName { get; set; }

    /// <summary>Gets or sets a short code for why the state changed (<c>space-recovered</c>, <c>favorite</c>, <c>keep-undone</c>...).</summary>
    public string? Reason { get; set; }

    /// <summary>Gets or sets the kept notice this one replaces.</summary>
    public Guid? ReplacesNoticeId { get; set; }

    /// <summary>Gets or sets what the last attempt to prune it ran into (jellyboost-grab was down...), shown to administrators.</summary>
    public string? Note { get; set; }

    /// <summary>Gets or sets how many bytes pruning freed.</summary>
    public long FreedBytes { get; set; }
}
