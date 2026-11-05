using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// A "search for a better version" that is waiting for its files to be ready: restored to the library disk and known to
/// jellyboost-grab again. At most one per library item. It survives a restart; the worker in <c>Jellyboost.Releases</c> walks it through
/// its phases and removes it when the search has started, was cancelled or gave up.
/// </summary>
public class ReleasesPendingSearch
{
    /// <summary>Phase: the files are being copied back to the library disk.</summary>
    public const string PhaseRestoring = "restoring";

    /// <summary>Phase: the files are back; waiting for jellyboost-grab to measure them again.</summary>
    public const string PhaseWaitingForGrab = "waiting-for-grab";

    /// <summary>Gets or sets the library item the search was asked for (movie, episode, season or series).</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the user who asked, if known.</summary>
    public Guid? UserId { get; set; }

    /// <summary>Gets or sets the phase, <see cref="PhaseRestoring"/> or <see cref="PhaseWaitingForGrab"/>.</summary>
    public string Phase { get; set; } = PhaseRestoring;

    /// <summary>Gets or sets when the search was asked for (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Gets or sets when the phase last changed (UTC).</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>Gets or sets when the wait for jellyboost-grab began (UTC); null while restoring.</summary>
    public DateTime? WaitingSince { get; set; }

    /// <summary>Gets or sets the restore jobs this search queued itself (a JSON array of ids); a cancel removes those still queued.</summary>
    public string JobIds { get; set; } = "[]";

    /// <summary>Gets or sets how many times restores were queued again because a job vanished or failed.</summary>
    public int Requeues { get; set; }
}
