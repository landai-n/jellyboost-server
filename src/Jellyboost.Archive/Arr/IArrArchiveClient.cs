namespace Jellyboost.Archive.Arr;

/// <summary>Outcome of an unmonitor/restore call.</summary>
public enum ArrOutcome
{
    /// <summary>Applied (or already in the wanted state).</summary>
    Done,

    /// <summary>Not applied because the arr is unconfigured/unreachable/does not know the item; retry later.</summary>
    Skipped,
}

/// <summary>Result of <see cref="IArrArchiveClient.UnmonitorAsync"/> and <see cref="IArrArchiveClient.RestoreAsync"/>.</summary>
/// <param name="Outcome">Done or Skipped.</param>
/// <param name="Reason">Why skipped.</param>
/// <param name="Message">Detail.</param>
/// <param name="Rescanned">A rescan command was issued (restore).</param>
/// <param name="Verified">True/false when the re-import was verified; null when not waited for or not verifiable.</param>
/// <param name="Problems">Verification findings (missing episodes, no file...).</param>
/// <param name="Snapshot">The snapshot to persist (Unmonitored flag updated).</param>
public sealed record ArrOperationResult(
    ArrOutcome Outcome,
    ArrSkipReason? Reason,
    string? Message,
    bool Rescanned,
    bool? Verified,
    IReadOnlyList<string> Problems,
    ArrSnapshot Snapshot);

/// <summary>A path resolved to arr records.</summary>
/// <param name="Service">The service.</param>
/// <param name="MovieId">Radarr movie id.</param>
/// <param name="SeriesId">Sonarr series id.</param>
/// <param name="FileId">moviefile / episodefile id.</param>
/// <param name="EpisodeIds">Sonarr episodes of the file (several for a multi-episode file).</param>
/// <param name="ArrPath">Movie or series folder in the arr's namespace.</param>
/// <param name="RelativePath">File path relative to that folder.</param>
public sealed record ArrResolvedPath(
    ArrServiceKind Service,
    int? MovieId,
    int? SeriesId,
    int? FileId,
    IReadOnlyList<int> EpisodeIds,
    string ArrPath,
    string RelativePath);

/// <summary>The arr could not be used (unconfigured, unreachable, error). Thrown by <see cref="IArrArchiveClient.ResolveAsync"/> only.</summary>
public sealed class ArrUnavailableException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ArrUnavailableException"/> class.</summary>
    /// <param name="reason">Reason code.</param>
    /// <param name="message">Message.</param>
    public ArrUnavailableException(ArrSkipReason reason, string message)
        : base(message)
    {
        Reason = reason;
    }

    /// <summary>Gets the reason.</summary>
    public ArrSkipReason Reason { get; }
}

/// <summary>Sonarr/Radarr side of the archive. No method ever sends an LTS path; none throws for an arr being down (except ResolveAsync).</summary>
public interface IArrArchiveClient
{
    /// <summary>
    /// Records arr ids, monitored state, quality, custom formats and the arr-releases tier. Call it once, before the
    /// first <see cref="UnmonitorAsync"/> (a later call would record the already-unmonitored state). Returns a skipped
    /// snapshot (with <see cref="ArrSnapshot.Target"/>) when the arr cannot be used; call again with that target to retry.
    /// </summary>
    /// <param name="target">What to snapshot.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The snapshot.</returns>
    Task<ArrSnapshot> SnapshotAsync(ArrTarget target, CancellationToken ct = default);

    /// <summary>
    /// Unmonitors the snapshot's episodes (PUT episode/monitor) or movie (PUT movie/editor). The series' own flag is
    /// never changed. Idempotent.
    /// </summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The result.</returns>
    Task<ArrOperationResult> UnmonitorAsync(ArrSnapshot snapshot, CancellationToken ct = default);

    /// <summary>
    /// Deletes the file records of a snapshot (DELETE moviefile / episodefile, which removes the files from the library disk) and
    /// unmonitors the movie or its episodes, so the title stays in the arr and can be requested again. Unmonitors first, so the
    /// arr never searches for what is being deleted. Idempotent; a file the arr no longer has counts as deleted. Used by the
    /// automatic pruning only; never sends an LTS path.
    /// </summary>
    /// <param name="snapshot">The snapshot of the files to delete.</param>
    /// <param name="deleteFiles">False to only unmonitor (files that are on LTS and unknown to the arr).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Done, or Skipped when the arr could not be used (nothing is then deleted for the part that failed).</returns>
    Task<ArrOperationResult> PruneAsync(ArrSnapshot snapshot, bool deleteFiles, CancellationToken ct = default);

    /// <summary>
    /// Re-applies the prior monitored states, issues one RescanSeries/RescanMovie for that item, optionally waits and
    /// verifies the file was re-imported under the same episode/movie ids. Idempotent.
    /// </summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The result.</returns>
    Task<ArrOperationResult> RestoreAsync(ArrSnapshot snapshot, CancellationToken ct = default);

    /// <summary>Maps a Jellyfin STS path to arr records. Null when the arr has no such file. Throws <see cref="ArrUnavailableException"/> or <see cref="ArrLtsPathException"/>.</summary>
    /// <param name="jellyfinPath">The path in the Jellyfin container.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The records or null.</returns>
    Task<ArrResolvedPath?> ResolveAsync(string jellyfinPath, CancellationToken ct = default);

    /// <summary>
    /// Finds a movie (Radarr) or series (Sonarr) by provider ids, then by its STS path, and reports what the arr says about it
    /// (id, title, original language). Read only; never sends an LTS path. Throws <see cref="ArrUnavailableException"/> when the arr cannot be used.
    /// </summary>
    /// <param name="query">What to look for.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The title, or null when the arr has none.</returns>
    Task<ArrTitleInfo?> FindTitleAsync(ArrTitleQuery query, CancellationToken ct = default);

    /// <summary>
    /// Asks the arr to rescan the title's folder (RescanMovie / RescanSeries), without waiting, so files that are back on disk are imported.
    /// Does not change monitoring. Never throws for an arr being down.
    /// </summary>
    /// <param name="query">The title.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>True when the command was issued; false when the arr is unconfigured, unreachable or does not know the title.</returns>
    Task<bool> RescanTitleAsync(ArrTitleQuery query, CancellationToken ct = default);
}
