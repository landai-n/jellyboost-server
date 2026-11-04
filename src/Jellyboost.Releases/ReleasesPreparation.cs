namespace Jellyboost.Releases;

/// <summary>What a pending search is doing.</summary>
/// <param name="Phase">restoring or waiting-for-arr.</param>
public sealed record PreparationState(string Phase);

/// <summary>
/// The wait between "search for a better version" on a title whose files are on the archive disk and the start of the walk:
/// the files are restored through the archive's own queue, the arr takes them back, arr-releases learns them, then the walk starts.
/// </summary>
public interface IReleasesPreparation
{
    /// <summary>Gets the pending search of an item.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The state, or null when nothing is pending.</returns>
    PreparationState? Get(Guid itemId);

    /// <summary>Queues the restore of the files that are on the archive disk and remembers that the search must start afterwards.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="files">All files of the item.</param>
    /// <param name="userId">The user who asked.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True when a pending search was created; false when one existed already.</returns>
    Task<bool> BeginAsync(Guid itemId, IReadOnlyList<ReleasesFile> files, Guid? userId, CancellationToken ct);

    /// <summary>Drops the pending search of an item and cancels the restore jobs it queued that have not started.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True when a pending search existed.</returns>
    Task<bool> CancelAsync(Guid itemId, CancellationToken ct);
}

/// <summary>Timing of the preparation worker.</summary>
public sealed class ReleasesPreparationOptions
{
    /// <summary>Gets or sets how often pending searches are looked at when nothing wakes the worker.</summary>
    public TimeSpan Tick { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets the first wait between two checks of arr-releases; it doubles up to <see cref="PollMax"/>.</summary>
    public TimeSpan PollInitial { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets the longest wait between two checks of arr-releases.</summary>
    public TimeSpan PollMax { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets or sets how long the arr and arr-releases get to take the restored files; then the search starts if arr-releases knows at least one, else it is dropped.</summary>
    public TimeSpan ArrTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Gets or sets the least time between two rescans asked of arr-releases.</summary>
    public TimeSpan ReleasesRescanGap { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Gets or sets how many times a vanished or failed restore is queued again before the search is dropped.</summary>
    public int MaxRequeues { get; set; } = 3;
}
