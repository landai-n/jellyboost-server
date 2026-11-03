using Jellyboost.Data.Entities;

namespace Jellyboost.Archive;

/// <summary>
/// Synchronous entry point to the mover for code that wants one file moved now, outside the job queue (tests, tools). The
/// queue, priorities, retries and triggers live in <see cref="ArchiveWorker"/> and <see cref="ArchiveRequestPlanner"/>.
/// </summary>
public sealed class ArchiveService
{
    /// <summary>Name of the file left in an emptied season (or series) folder so tools do not remove the folder.</summary>
    public const string MarkerFileName = ".jellyboost";

    private readonly ArchiveMover _mover;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveService"/> class.
    /// </summary>
    /// <param name="mover">The mover.</param>
    public ArchiveService(ArchiveMover mover)
    {
        _mover = mover;
    }

    /// <summary>Moves a file to LTS through the real pipeline (copy, SHA-256 verify, swap, drain) without queuing it.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The inventory row.</returns>
    public Task<StorageTier> ArchiveFileAsync(ArchiveFileRequest request, CancellationToken cancellationToken)
        => _mover.ArchiveAsync(null, request, request.ItemIds[0], null, cancellationToken);

    /// <summary>Moves a file back to STS through the real pipeline without queuing it.</summary>
    /// <param name="fileId">The file id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The inventory row.</returns>
    public Task<StorageTier> RestoreFileAsync(Guid fileId, CancellationToken cancellationToken)
        => _mover.RestoreAsync(null, fileId, null, cancellationToken);
}
