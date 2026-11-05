namespace Jellyboost.Archive.Grab;

/// <summary>jellyboost-grab side of the archive. No method ever sends an LTS path; none throws for the service being down (except <see cref="FindTitleAsync"/>).</summary>
public interface IGrabArchiveClient
{
    /// <summary>
    /// Records the title, which of its episodes are wanted, their files and tiers. Call it once, before the first
    /// <see cref="UnmonitorAsync"/> (a later call would record the already-unwanted state). Returns a skipped snapshot (with
    /// <see cref="GrabSnapshot.Target"/>) when the service cannot be used; call again with that target to retry.
    /// </summary>
    /// <param name="target">What to snapshot.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The snapshot.</returns>
    Task<GrabSnapshot> SnapshotAsync(GrabTarget target, CancellationToken ct = default);

    /// <summary>
    /// Stops wanting the snapshot's episodes (<c>PATCH /titles/{id}</c> with <c>episodes</c>) or movie (<c>wanted: false</c>). The
    /// series' own flag is never changed. Idempotent.
    /// </summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The result.</returns>
    Task<GrabOperationResult> UnmonitorAsync(GrabSnapshot snapshot, CancellationToken ct = default);

    /// <summary>
    /// Deletes the files of a snapshot (<c>DELETE /files/{id}</c>, which removes them from the library disk) and stops wanting the
    /// movie or its episodes, so the title stays known and can be requested again. Stops wanting first, so nothing is searched for
    /// what is being deleted. Idempotent; a file the service no longer has counts as deleted. Used by the automatic pruning only.
    /// </summary>
    /// <param name="snapshot">The snapshot of the files to delete.</param>
    /// <param name="deleteFiles">False to only stop wanting (files that are on LTS and unknown to the service).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Done, or Skipped when the service could not be used (nothing is then deleted for the part that failed).</returns>
    Task<GrabOperationResult> PruneAsync(GrabSnapshot snapshot, bool deleteFiles, CancellationToken ct = default);

    /// <summary>
    /// Has jellyboost-grab measure the title's files again (the archived files are back on disk), optionally checks they were
    /// found again under the same episode ids, then re-applies the prior wanted states. Idempotent.
    /// </summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The result.</returns>
    Task<GrabOperationResult> RestoreAsync(GrabSnapshot snapshot, CancellationToken ct = default);

    /// <summary>
    /// Finds a movie or series by TMDB id, then by the STS path of one of its files, and reports what jellyboost-grab says about
    /// it (id, name, original language). Read only; never sends an LTS path. Throws <see cref="GrabUnavailableException"/> when the service cannot be used.
    /// </summary>
    /// <param name="query">What to look for.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The title, or null when jellyboost-grab has none.</returns>
    Task<GrabTitleInfo?> FindTitleAsync(GrabTitleQuery query, CancellationToken ct = default);

    /// <summary>
    /// Has jellyboost-grab measure the title's files from disk again, without waiting, so files that are back on disk are found.
    /// Does not change what is wanted. Never throws for the service being down.
    /// </summary>
    /// <param name="query">The title.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>True when the rescan was done; false when the service is unconfigured, unreachable or does not know the title.</returns>
    Task<bool> RescanTitleAsync(GrabTitleQuery query, CancellationToken ct = default);
}
