using Jellyboost.Archive;
using Jellyboost.Archive.Arr;
using Jellyboost.Data.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Prune;

/// <summary>How an attempt to delete a title ended.</summary>
public enum PruneOutcomeKind
{
    /// <summary>The files are gone.</summary>
    Pruned,

    /// <summary>Not done; try again at the next run (the arr is down, a file is moving).</summary>
    Postponed,

    /// <summary>There was nothing left to delete: the title is not in the library any more.</summary>
    Gone,
}

/// <summary>The result of pruning one title.</summary>
/// <param name="Kind">How it ended.</param>
/// <param name="Reason">A short code for a postponement (<c>arr-unreachable</c>, <c>moving</c>...).</param>
/// <param name="FreedBytes">Bytes deleted or queued for deletion on LTS.</param>
public sealed record PruneOutcome(PruneOutcomeKind Kind, string? Reason, long FreedBytes);

/// <summary>
/// Deletes the files of one movie or season: asks the arr to unmonitor and delete (the title stays in the arr, so it can be
/// requested again), deletes what is left on STS, queues the LTS deletes (the disk wakes once per batch) and removes the
/// inventory rows and library items. Watch history stays: Jellyfin keeps the user data of removed items.
/// </summary>
public sealed class PruneExecutor
{
    private static readonly HashSet<string> SidecarExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".sub", ".idx", ".vtt", ".sup", ".nfo", ".jpg", ".jpeg", ".png", ".tbn",
    };

    private readonly ILibraryManager _libraryManager;
    private readonly ArchiveInventory _inventory;
    private readonly ArchiveRequestPlanner _planner;
    private readonly IArrArchiveClient? _arr;
    private readonly ILogger<PruneExecutor> _logger;

    /// <summary>Initializes a new instance of the <see cref="PruneExecutor"/> class.</summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="inventory">The inventory.</param>
    /// <param name="planner">The planner (files of an item).</param>
    /// <param name="logger">The logger.</param>
    /// <param name="arr">The arr client; without one the files are not tracked by any arr.</param>
    public PruneExecutor(ILibraryManager libraryManager, ArchiveInventory inventory, ArchiveRequestPlanner planner, ILogger<PruneExecutor> logger, IArrArchiveClient? arr = null)
    {
        _libraryManager = libraryManager;
        _inventory = inventory;
        _planner = planner;
        _logger = logger;
        _arr = arr;
    }

    private sealed record Piece(PlannedFile File, BaseItem Item, StorageTier? Row)
    {
        public bool OnLts => Row is { ServedFromLts: true };
    }

    /// <summary>Deletes the files of a title.</summary>
    /// <param name="notice">The notice of the title.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>How it ended.</returns>
    public async Task<PruneOutcome> PruneAsync(PruneNotice notice, CancellationToken ct)
    {
        if (_libraryManager.GetItemById(notice.ItemId) is not { } root)
        {
            return new PruneOutcome(PruneOutcomeKind.Gone, null, 0);
        }

        var pieces = _planner.Expand(root)
            .Select(f => _libraryManager.GetItemById(f.ItemId) is { } item ? new Piece(f, item, _inventory.GetByFile(f.FileId)) : null)
            .OfType<Piece>()
            .ToList();
        if (pieces.Count == 0)
        {
            return new PruneOutcome(PruneOutcomeKind.Gone, null, 0);
        }

        if (pieces.Any(p => p.Row is { Tier: StorageTier.Archiving or StorageTier.LtsDraining or StorageTier.Restoring or StorageTier.StsDraining }))
        {
            return new PruneOutcome(PruneOutcomeKind.Postponed, "moving", 0);
        }

        // nothing may be moved or replaced under our hands
        var scopes = new List<IDisposable>();
        try
        {
            foreach (var piece in pieces)
            {
                var scope = _inventory.TryBeginMove(piece.File.FileId);
                if (scope is null)
                {
                    return new PruneOutcome(PruneOutcomeKind.Postponed, "moving", 0);
                }

                scopes.Add(scope);
            }

            if (await ArrPhaseAsync(root, pieces, ct).ConfigureAwait(false) is { } postponed)
            {
                return postponed;
            }

            long freed = 0;
            foreach (var piece in pieces)
            {
                freed += await DeletePieceAsync(piece, ct).ConfigureAwait(false);
            }

            return new PruneOutcome(PruneOutcomeKind.Pruned, null, freed);
        }
        finally
        {
            foreach (var scope in scopes)
            {
                scope.Dispose();
            }
        }
    }

    // ---------------------------------------------------------------- the arr

    // The arr goes first: unmonitor (so it never searches for what is being deleted), then delete its file records. Any arr that
    // cannot be asked postpones the whole title, before a single file is touched.
    private async Task<PruneOutcome?> ArrPhaseAsync(BaseItem root, List<Piece> pieces, CancellationToken ct)
    {
        if (_arr is null)
        {
            return null;
        }

        var work = new List<(ArrSnapshot Snapshot, bool DeleteFiles)>();
        try
        {
            var onSts = pieces.Where(p => !p.OnLts).ToList();
            if (onSts.Count > 0 && BuildTarget(root, onSts) is { } target)
            {
                var snapshot = await _arr.SnapshotAsync(target, ct).ConfigureAwait(false);
                if (snapshot.Captured)
                {
                    work.Add((snapshot, true));
                }
                else if (MustWait(snapshot))
                {
                    return new PruneOutcome(PruneOutcomeKind.Postponed, "arr-unreachable", 0);
                }
            }

            // archived files were unmonitored when they were archived; an arr that was down then is asked again now
            foreach (var piece in pieces.Where(p => p.OnLts))
            {
                var stored = ArrSnapshotJson.Deserialize(piece.Row!.ArrSnapshot);
                if (stored is { Captured: true, Unmonitored: true })
                {
                    continue;
                }

                var snapshot = stored is { Captured: true } ? stored : await _arr.SnapshotAsync(stored?.Target ?? ArrTargetBuilder.Build(_libraryManager, [piece.Item.Id], piece.Row.StsPath)!, ct).ConfigureAwait(false);
                if (snapshot.Captured)
                {
                    work.Add((snapshot, false));
                }
                else if (MustWait(snapshot))
                {
                    return new PruneOutcome(PruneOutcomeKind.Postponed, "arr-unreachable", 0);
                }
            }

            foreach (var (snapshot, deleteFiles) in work)
            {
                var result = await _arr.PruneAsync(snapshot, deleteFiles, ct).ConfigureAwait(false);
                if (result.Outcome != ArrOutcome.Done)
                {
                    _logger.LogInformation("Pruning {Title} postponed: the arr said {Reason}", root.Name, result.Message ?? result.Reason?.ToString());
                    return new PruneOutcome(PruneOutcomeKind.Postponed, "arr-unreachable", 0);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Pruning {Title} postponed: the arr could not be asked", root.Name);
            return new PruneOutcome(PruneOutcomeKind.Postponed, "arr-unreachable", 0);
        }

        return null;
    }

    // Only an arr that answered "I don't know this title" is safe to prune without: an unconfigured arr or a path
    // that maps to no arr folder usually means lost settings, and deleting then would let the arr download it again.
    private static bool MustWait(ArrSnapshot snapshot)
        => snapshot.SkipReason is not ArrSkipReason.NotInArr;

    private ArrTarget? BuildTarget(BaseItem root, List<Piece> onSts)
    {
        var first = ArrTargetBuilder.Build(_libraryManager, [onSts[0].Item.Id], onSts[0].Item.Path);
        if (first is null || root is Movie)
        {
            return first;
        }

        var episodes = onSts.SelectMany(p => ArrTargetBuilder.Build(_libraryManager, [p.Item.Id], p.Item.Path)?.Episodes ?? []).Distinct().ToList();
        return first with { Paths = onSts.Select(p => p.Item.Path).ToList(), Episodes = episodes };
    }

    // ---------------------------------------------------------------- the files

    private async Task<long> DeletePieceAsync(Piece piece, CancellationToken ct)
    {
        long bytes = piece.Row?.Bytes is > 0 and var b ? b : piece.Item.Size ?? 0;
        if (piece.Row is { ServedFromLts: true } row)
        {
            // the disk is asleep: the deletes wait in the queue and run in one batch while it is awake
            await _inventory.QueueLtsDeleteAsync(row.LtsPath, "pruned", row.FileId, row.Bytes, ct).ConfigureAwait(false);
            foreach (var sidecar in _inventory.GetSidecars(row).Select(s => s.Lts).Where(p => !string.IsNullOrEmpty(p)))
            {
                await _inventory.QueueLtsDeleteAsync(sidecar, "pruned", row.FileId, 0, ct).ConfigureAwait(false);
            }
        }
        else if (piece.Item.Path is { Length: > 0 } path && !_inventory.IsArchivedPath(path))
        {
            DeleteOnSts(path);
            foreach (var sidecar in (piece.Row is null ? [] : _inventory.GetSidecars(piece.Row)).Select(s => s.Sts).Where(p => !string.IsNullOrEmpty(p)))
            {
                TryDelete(sidecar);
            }
        }

        if (piece.Row is not null)
        {
            await _inventory.RemoveAsync(piece.File.FileId, ct).ConfigureAwait(false);
        }

        try
        {
            // the library forgets the item (its user data stays, detached, and comes back with the title); no file is touched
            _libraryManager.DeleteItem(piece.Item, new DeleteOptions { DeleteFileLocation = false, DeleteFromExternalProvider = false });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The library could not drop {Item} after its files were deleted; the next scan will", piece.Item.Id);
        }

        return bytes;
    }

    private void DeleteOnSts(string path)
    {
        var directory = Path.GetDirectoryName(path);
        var name = Path.GetFileNameWithoutExtension(path);
        TryDelete(path);
        if (directory is null || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var other = Path.GetFileName(file);
                if (SidecarExtensions.Contains(Path.GetExtension(other)) && (other.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase) || other.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase)))
                {
                    TryDelete(file);
                }
            }

            if (!Directory.EnumerateFileSystemEntries(directory).Any() && !IsLibraryRoot(directory))
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not tidy {Directory}", directory);
        }
    }

    private bool IsLibraryRoot(string directory)
        => _libraryManager.GetVirtualFolders().SelectMany(f => f.Locations ?? [])
            .Any(l => string.Equals(Path.TrimEndingDirectorySeparator(l), Path.TrimEndingDirectorySeparator(directory), StringComparison.Ordinal));

    private void TryDelete(string path)
    {
        try
        {
            if (!_inventory.IsArchivedPath(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete {Path}", path);
        }
    }
}
