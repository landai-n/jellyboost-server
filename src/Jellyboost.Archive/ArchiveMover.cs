using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Jellyboost.Archive.Arr;
using Jellyboost.Data.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>Names of the points at which a test can pause (or crash) the mover.</summary>
public static class MoverPoints
{
    /// <summary>Before anything is copied (archive).</summary>
    public const string ArchiveStart = "archive.start";

    /// <summary>After each copied chunk (archive); called only when a hook is set.</summary>
    public const string ArchiveCopying = "archive.copying";

    /// <summary>The copy ended, nothing verified yet (archive).</summary>
    public const string ArchiveCopied = "archive.copied";

    /// <summary>The copy is verified, the swap has not happened (archive).</summary>
    public const string ArchiveVerified = "archive.verified";

    /// <summary>The swap happened (state LTS_DRAINING), the drain has not run (archive).</summary>
    public const string ArchiveSwapped = "archive.swapped";

    /// <summary>Before anything is copied (restore).</summary>
    public const string RestoreStart = "restore.start";

    /// <summary>After each copied chunk (restore).</summary>
    public const string RestoreCopying = "restore.copying";

    /// <summary>The copy ended, nothing verified yet (restore).</summary>
    public const string RestoreCopied = "restore.copied";

    /// <summary>The copy is verified, the swap has not happened (restore).</summary>
    public const string RestoreVerified = "restore.verified";

    /// <summary>The swap happened (state STS_DRAINING), the drain has not run (restore).</summary>
    public const string RestoreSwapped = "restore.swapped";

    /// <summary>A drain is about to delete the old copy.</summary>
    public const string DrainDelete = "drain.delete";
}

/// <summary>Context handed to the pause hook.</summary>
/// <param name="Name">One of <see cref="MoverPoints"/>.</param>
/// <param name="Job">The job, if the move comes from the queue.</param>
/// <param name="FileId">The file.</param>
/// <param name="BytesDone">Bytes copied so far.</param>
public sealed record MoverPoint(string Name, ArchiveJob? Job, Guid FileId, long BytesDone);

/// <summary>Thrown by a test hook to simulate the process dying: the mover does no cleanup at all.</summary>
public sealed class MoverCrashException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="MoverCrashException"/> class.</summary>
    public MoverCrashException()
        : base("Simulated crash")
    {
    }
}

/// <summary>The job cannot run now (no space); it is retried later without counting as a failure.</summary>
public sealed class MoverDeferredException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="MoverDeferredException"/> class.</summary>
    /// <param name="message">Why.</param>
    public MoverDeferredException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="MoverDeferredException"/> class for a lack of space.</summary>
    /// <param name="message">Why.</param>
    /// <param name="reason">The job's defer reason, <see cref="ArchiveJob.DeferLtsSpace"/> or <see cref="ArchiveJob.DeferStsSpace"/>.</param>
    /// <param name="bytesNeeded">The bytes the move needs; 0 if unknown.</param>
    public MoverDeferredException(string message, string reason, long bytesNeeded)
        : base(message)
    {
        Reason = reason;
        BytesNeeded = bytesNeeded;
    }

    /// <summary>Gets the defer reason recorded on the job, if any.</summary>
    public string? Reason { get; }

    /// <summary>Gets the bytes the move needs; 0 if unknown.</summary>
    public long BytesNeeded { get; }
}

/// <summary>A destination file exists and differs; an admin must pick keep-source or keep-destination.</summary>
public sealed class MoverConflictException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="MoverConflictException"/> class.</summary>
    /// <param name="message">The colliding names.</param>
    public MoverConflictException(string message)
        : base(message)
    {
    }
}

/// <summary>The copy does not match the source (hash or size).</summary>
public sealed class MoverVerifyException : IOException
{
    /// <summary>Initializes a new instance of the <see cref="MoverVerifyException"/> class.</summary>
    /// <param name="message">What differs.</param>
    public MoverVerifyException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Moves media files between STS and LTS: copy to <c>.jbpart</c> with a streamed SHA-256, verify, swap under one
/// compare-and-swap of the inventory, repoint the library items, then drain (delete the old copy once no reader holds it).
/// Port of <c>archiverr/server/src/jobs.ts</c> for the per-file state machine described in the plan.
/// </summary>
public sealed class ArchiveMover
{
    /// <summary>Name of the file left in an emptied season (or series) folder so tools do not remove the folder.</summary>
    public const string MarkerFileName = ArchiveService.MarkerFileName;

    /// <summary>Suffix of a partial copy; never served.</summary>
    public const string PartSuffix = ".jbpart";

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".webm", ".mpg", ".mpeg", ".flv", ".iso", ".vob", ".divx",
        ".mp3", ".flac", ".m4a", ".aac", ".ogg", ".opus", ".wav", ".wma",
    };

    private readonly ArchiveInventory _inventory;
    private readonly ArchiveJobStore _store;
    private readonly ArchiveOptions _options;
    private readonly ArchivePreparationService _preparation;
    private readonly ArchiveRequestPlanner _planner;
    private readonly ILibraryManager _libraryManager;
    private readonly FileReaderRegistry _readers;
    private readonly IArchiveDiskInfo _disk;
    private readonly IServiceProvider _services;
    private readonly ILogger<ArchiveMover> _logger;
    private readonly ConcurrentDictionary<Guid, byte> _draining = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _arrRetryAt = new();
    private readonly Stopwatch _throttleClock = Stopwatch.StartNew();
    private long _throttleBytes;
    private double _throttleStart;
    private volatile bool _throttled;
    private Guid _currentJob;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveMover"/> class.
    /// </summary>
    /// <param name="inventory">The inventory.</param>
    /// <param name="store">The job store.</param>
    /// <param name="options">The options.</param>
    /// <param name="preparation">The preparation.</param>
    /// <param name="planner">The planner.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="readers">The reader registry.</param>
    /// <param name="disk">The disk info.</param>
    /// <param name="services">The service provider (the arr client is optional).</param>
    /// <param name="logger">The logger.</param>
    public ArchiveMover(
        ArchiveInventory inventory,
        ArchiveJobStore store,
        ArchiveOptions options,
        ArchivePreparationService preparation,
        ArchiveRequestPlanner planner,
        ILibraryManager libraryManager,
        FileReaderRegistry readers,
        IArchiveDiskInfo disk,
        IServiceProvider services,
        ILogger<ArchiveMover> logger)
    {
        _inventory = inventory;
        _store = store;
        _options = options;
        _preparation = preparation;
        _planner = planner;
        _libraryManager = libraryManager;
        _readers = readers;
        _disk = disk;
        _services = services;
        _logger = logger;
    }

    /// <summary>Gets or sets the hook called at every <see cref="MoverPoints"/>; tests pause it, or throw <see cref="MoverCrashException"/>.</summary>
    public Func<MoverPoint, CancellationToken, Task>? PausePoint { get; set; }

    /// <summary>Gets or sets a value indicating whether the queued LTS deletes are held back whatever the state of the disk (a maintenance switch; tests use it to observe the queue).</summary>
    public bool DeferredDeletesPaused { get; set; }

    /// <summary>Gets a value indicating whether the mover is currently held to the throttled rate (never while idle).</summary>
    public bool Throttled => _throttled && _currentJob != Guid.Empty;

    /// <summary>Gets the job the mover is working on (empty when idle).</summary>
    public Guid CurrentJobId => _currentJob;

    /// <summary>Gets the files whose old copy still waits for its readers.</summary>
    public IReadOnlyCollection<Guid> DrainingFiles => _draining.Keys.ToArray();

    private IArrArchiveClient? Arr => _services.GetService<IArrArchiveClient>();

    // ------------------------------------------------------------------ queue interface

    /// <summary>What the mover can do with a queued job right now.</summary>
    /// <param name="job">The job.</param>
    /// <param name="policyBlocked">Set when a policy job found its file being read: the caller cancels the rest of the group.</param>
    /// <returns>The verdict.</returns>
    public JobEligibility Evaluate(ArchiveJob job, out bool policyBlocked)
    {
        policyBlocked = false;
        var row = _inventory.GetByFile(job.FileId);
        var tier = row?.Tier ?? StorageTier.Sts;
        if (job.Kind == ArchiveJob.KindArchive)
        {
            if (tier is StorageTier.Lts or StorageTier.LtsDraining)
            {
                return JobEligibility.Noop;
            }

            if (tier != StorageTier.Sts)
            {
                return JobEligibility.Wait;
            }

            var path = row?.StsPath ?? _libraryManager.GetItemById(job.ItemId)?.Path;
            if (path is not null && _readers.Count(SidecarPaths(row, path)) > 0)
            {
                policyBlocked = job.Origin == ArchiveJob.OriginPolicy;
                return JobEligibility.Wait; // archive requested while a reader holds the file: wait until readers end
            }

            return JobEligibility.Run;
        }

        return tier switch
        {
            StorageTier.Sts or StorageTier.StsDraining => JobEligibility.Noop,
            StorageTier.Lts => JobEligibility.Run,
            _ => JobEligibility.Wait,
        };
    }

    /// <summary>Runs a claimed job to its end and records the outcome.</summary>
    /// <param name="job">The job (state running).</param>
    /// <param name="stopping">Cancelled when the host stops.</param>
    /// <returns>A task.</returns>
    public async Task RunJobAsync(ArchiveJob job, CancellationToken stopping)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _store.RegisterRunning(job.Id, cts);
        _currentJob = job.Id;
        try
        {
            if ((await _store.GetAsync(job.Id, CancellationToken.None).ConfigureAwait(false))?.State != ArchiveJob.Running)
            {
                return; // cancelled between the claim and the start
            }

            if (job.Kind == ArchiveJob.KindArchive)
            {
                var request = _planner.DescribeForArchive(job.ItemId);
                var existing = _inventory.GetByFile(job.FileId);
                if (request is null && existing is not null)
                {
                    request = new ArchiveFileRequest(existing.StsPath, Path.GetDirectoryName(Path.GetDirectoryName(existing.StsPath)) ?? string.Empty, ParseIds(existing.ItemIds), existing.SeriesId, existing.SeasonId);
                }

                if (request is null)
                {
                    throw new FileNotFoundException("The item is gone or has no file: " + job.ItemId);
                }

                await ArchiveAsync(job, request, job.FileId, job.Resolution, cts.Token).ConfigureAwait(false);
            }
            else
            {
                await RestoreAsync(job, job.FileId, job.Resolution, cts.Token).ConfigureAwait(false);
            }

            await _store.CompleteAsync(job.Id, ArchiveJob.Done, null, null, false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (MoverCrashException)
        {
            _draining.Clear(); // a dead process remembers nothing
            _logger.LogWarning("Simulated crash in job {Job}; nothing cleaned up", job.Id);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            _logger.LogInformation("Job {Job} ({Title}) was cancelled", job.Id, job.Title);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            _logger.LogInformation("Job {Job} interrupted by shutdown; recovery will requeue it", job.Id);
        }
        catch (MoverDeferredException ex)
        {
            await DeferAsync(job, ex.Message, ex.Reason, ex.BytesNeeded).ConfigureAwait(false);
        }
        catch (IOException ex) when (ArchiveDiskFull.IsDiskFull(ex))
        {
            // the disk filled during the copy (the partial file is already gone): wait for room like a refusal up front, no failure counted
            var onLts = job.Kind == ArchiveJob.KindArchive;
            await DeferAsync(job, "The " + (onLts ? "archive" : "library") + " disk ran out of space during the copy", onLts ? ArchiveJob.DeferLtsSpace : ArchiveJob.DeferStsSpace, 0).ConfigureAwait(false);
        }
        catch (MoverConflictException ex)
        {
            _logger.LogWarning("Job {Job} ({Title}) needs an admin: {Reason}", job.Id, job.Title, ex.Message);
            await _store.CompleteAsync(job.Id, ArchiveJob.Failed, ex.Message, null, true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var attempts = job.Attempts + 1;
            var give = attempts >= _options.MaxAttempts;
            _logger.LogError(ex, "Job {Job} ({Title}) failed (attempt {Attempt}/{Max})", job.Id, job.Title, attempts, _options.MaxAttempts);
            await _store.UpdateAsync(
                job.Id,
                j =>
                {
                    if (j.State == ArchiveJob.Cancelled)
                    {
                        return;
                    }

                    j.Attempts = attempts;
                    j.DeferReason = null;
                    j.LastError = ex.Message;
                    j.State = give ? ArchiveJob.Failed : ArchiveJob.Queued;
                    j.NextAttemptAt = give ? null : DateTime.UtcNow + TimeSpan.FromTicks(_options.RetryBackoff.Ticks * (1L << Math.Min(attempts - 1, 10)));
                    j.FinishedAt = give ? DateTime.UtcNow : null;
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _currentJob = Guid.Empty;
            _store.UnregisterRunning(job.Id);
        }
    }

    private async Task DeferAsync(ArchiveJob job, string message, string? reason, long bytesNeeded)
    {
        _logger.LogWarning("Job {Job} ({Title}) deferred: {Reason}", job.Id, job.Title, message);
        await _store.UpdateAsync(
            job.Id,
            j =>
            {
                if (j.State == ArchiveJob.Cancelled)
                {
                    return;
                }

                j.State = ArchiveJob.Queued;
                j.LastError = message;
                j.NextAttemptAt = DateTime.UtcNow + _options.DeferralDelay;
                j.Conflict = false;
                j.DeferReason = reason;
                j.BytesDone = 0;
                if (bytesNeeded > 0)
                {
                    j.BytesTotal = bytesNeeded;
                }
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ archive

    /// <summary>
    /// Archives one file: copy to LTS, verify, swap, repoint the items, unmonitor in the arr, and drain when no reader holds
    /// the STS copy. Cleans up and rethrows on failure before the swap.
    /// </summary>
    /// <param name="job">The job, if it comes from the queue.</param>
    /// <param name="request">The file.</param>
    /// <param name="fileId">The file id.</param>
    /// <param name="resolution">Conflict resolution.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The inventory row after the swap.</returns>
    public async Task<StorageTier> ArchiveAsync(ArchiveJob? job, ArchiveFileRequest request, Guid fileId, string? resolution, CancellationToken cancellationToken)
    {
        var existing = _inventory.GetByFile(fileId);
        if (existing is { Tier: StorageTier.Lts or StorageTier.LtsDraining })
        {
            return existing;
        }

        using var move = _inventory.TryBeginMove(fileId) ?? throw new InvalidOperationException("The file is already being moved: " + request.StsPath);
        var stsPath = request.StsPath;
        var info = new FileInfo(stsPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException("The file is not on STS", stsPath);
        }

        var bytes = info.Length;
        var stamp = (info.Length, info.LastWriteTimeUtc);
        ArchiveLayout.EnsureUniqueLeaf(request.LibraryRoot, _libraryManager.GetVirtualFolders().SelectMany(f => f.Locations ?? []));
        var ltsPath = ArchiveLayout.LtsPathFor(_inventory.LtsPrefix, request.LibraryRoot, stsPath);
        var ltsDir = Path.GetDirectoryName(ltsPath)!;
        var stsDir = Path.GetDirectoryName(stsPath)!;

        var sidecars = FindSidecars(stsPath).Select(f => new ArchiveInventory.SidecarPair(f, Path.Combine(ltsDir, Path.GetFileName(f)))).ToList();
        var total = bytes + sidecars.Sum(s => new FileInfo(s.Sts).Length);
        if (_disk.GetFreeBytes(_inventory.LtsPrefix) < total + _options.LtsFreeSpaceMarginBytes)
        {
            throw new MoverDeferredException("Not enough free space on LTS for " + Path.GetFileName(stsPath), ArchiveJob.DeferLtsSpace, total);
        }

        foreach (var itemId in request.ItemIds)
        {
            await _preparation.PrepareAsync(itemId, cancellationToken).ConfigureAwait(false);
        }

        await PointAsync(MoverPoints.ArchiveStart, job, fileId, 0, cancellationToken).ConfigureAwait(false);

        // plans: main file first. Collisions on LTS (ghost files, crash leftovers) are decided before anything is copied.
        var pairs = new List<(string Src, string Dst)> { (stsPath, ltsPath) };
        pairs.AddRange(sidecars.Select(s => (s.Sts, s.Lts)));
        await DropPendingDeletesAsync(pairs.Select(p => p.Dst), cancellationToken).ConfigureAwait(false);
        var plans = await PlanCopiesAsync(pairs, resolution, cancellationToken).ConfigureAwait(false);

        // state ARCHIVING (the serving path stays STS)
        var ids = request.ItemIds.ToArray();
        void Fill(StorageTier r)
        {
            r.ItemIds = JsonSerializer.Serialize(ids);
            r.SeriesId = request.SeriesId;
            r.SeasonId = request.SeasonId;
            r.StsPath = stsPath;
            r.LtsPath = ltsPath;
            r.Sidecars = JsonSerializer.Serialize(sidecars);
            r.Bytes = bytes;
        }

        if (existing is null)
        {
            var row = new StorageTier { FileId = fileId, Tier = StorageTier.Archiving, MovedAt = DateTime.UtcNow };
            Fill(row);
            await _inventory.UpsertAsync(row, CancellationToken.None).ConfigureAwait(false);
        }
        else if (!await _inventory.TryTransitionAsync(fileId, StorageTier.Sts, StorageTier.Archiving, Fill, CancellationToken.None).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The file is no longer on STS: " + stsPath);
        }

        string? snapshotJson = null;
        try
        {
            Directory.CreateDirectory(ltsDir);
            _readers.NoteLtsActivity();
            await CopyAndVerifyAsync(plans, job, fileId, total, MoverPoints.ArchiveCopying, MoverPoints.ArchiveCopied, MoverPoints.ArchiveVerified, cancellationToken).ConfigureAwait(false);

            // the first snapshot only; the arr state must be recorded before it is changed
            snapshotJson = await SnapshotAsync(fileId, ids, stsPath, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            var now = new FileInfo(stsPath);
            if (!now.Exists || (now.Length, now.LastWriteTimeUtc) != stamp)
            {
                throw new IOException("The source changed while it was copied: " + stsPath);
            }
        }
        catch (MoverCrashException)
        {
            throw;
        }
        catch
        {
            await AbortArchiveAsync(fileId, plans).ConfigureAwait(false);
            throw;
        }

        // ---- swap: rename into place, flip the serving path in one compare-and-swap, repoint the items. No undo from here.
        foreach (var plan in plans.Where(p => p.Copy))
        {
            File.Move(plan.Part, plan.Dst, true);
        }

        var swapped = await _inventory.TryTransitionAsync(
            fileId,
            StorageTier.Archiving,
            StorageTier.LtsDraining,
            r =>
            {
                r.Sidecars = JsonSerializer.Serialize(sidecars);
                if (snapshotJson is not null)
                {
                    r.ArrSnapshot = snapshotJson;
                }
            },
            CancellationToken.None).ConfigureAwait(false);
        if (!swapped)
        {
            foreach (var plan in plans.Where(p => p.Copy))
            {
                File.Delete(plan.Dst);
            }

            throw new InvalidOperationException("The state of the file changed during the move: " + stsPath);
        }

        await PointItemsAsync(ids, ltsPath, sidecars.ToDictionary(s => s.Sts, s => s.Lts), CancellationToken.None).ConfigureAwait(false);
        _logger.LogInformation("Archived {Sts} to {Lts}", stsPath, ltsPath);

        await PointAsync(MoverPoints.ArchiveSwapped, job, fileId, total, CancellationToken.None).ConfigureAwait(false);
        _draining[fileId] = 0; // registered only now: a crash at the point above loses it, as a real crash would
        await UnmonitorSafeAsync(fileId).ConfigureAwait(false);
        await TryDrainAsync(fileId).ConfigureAwait(false);
        return _inventory.GetByFile(fileId)!;
    }

    // ------------------------------------------------------------------ restore

    /// <summary>
    /// Restores one file: copy back to STS (merging into the existing folder), verify, swap, repoint the items, re-monitor in
    /// the arr, and drain the LTS copy once no reader holds it.
    /// </summary>
    /// <param name="job">The job, if it comes from the queue.</param>
    /// <param name="fileId">The file id.</param>
    /// <param name="resolution">Conflict resolution.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The inventory row after the swap.</returns>
    public async Task<StorageTier> RestoreAsync(ArchiveJob? job, Guid fileId, string? resolution, CancellationToken cancellationToken)
    {
        var row = _inventory.GetByFile(fileId) ?? throw new InvalidOperationException("Unknown file " + fileId);
        if (row.Tier is StorageTier.Sts or StorageTier.StsDraining)
        {
            return row;
        }

        if (row.Tier != StorageTier.Lts)
        {
            throw new InvalidOperationException($"The file is {row.Tier}, not LTS");
        }

        using var move = _inventory.TryBeginMove(fileId) ?? throw new InvalidOperationException("The file is already being moved: " + row.StsPath);
        var sidecars = _inventory.GetSidecars(row).ToList();
        var ltsInfo = new FileInfo(row.LtsPath);
        _readers.NoteLtsActivity();
        if (!ltsInfo.Exists)
        {
            throw new FileNotFoundException("The archived file is missing on LTS", row.LtsPath);
        }

        var bytes = ltsInfo.Length;
        var total = bytes + sidecars.Where(s => File.Exists(s.Lts)).Sum(s => new FileInfo(s.Lts).Length);
        var stsDir = Path.GetDirectoryName(row.StsPath)!;
        if (_disk.GetFreeBytes(stsDir) < total + _options.StsFreeSpaceMarginBytes)
        {
            // play still works from LTS; the restore waits and an admin sees the reason on the job
            throw new MoverDeferredException("Not enough free space on STS to restore " + Path.GetFileName(row.StsPath), ArchiveJob.DeferStsSpace, total);
        }

        await PointAsync(MoverPoints.RestoreStart, job, fileId, 0, cancellationToken).ConfigureAwait(false);

        var pairs = new List<(string Src, string Dst)> { (row.LtsPath, row.StsPath) };
        pairs.AddRange(sidecars.Where(s => File.Exists(s.Lts)).Select(s => (s.Lts, s.Sts)));
        Directory.CreateDirectory(stsDir); // merge into the folder as it is now (new files may have been added since)
        var plans = await PlanCopiesAsync(pairs, resolution, cancellationToken).ConfigureAwait(false);

        if (!await _inventory.TryTransitionAsync(fileId, StorageTier.Lts, StorageTier.Restoring, null, CancellationToken.None).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The file is no longer on LTS: " + row.LtsPath);
        }

        try
        {
            await CopyAndVerifyAsync(plans, job, fileId, total, MoverPoints.RestoreCopying, MoverPoints.RestoreCopied, MoverPoints.RestoreVerified, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (MoverCrashException)
        {
            throw;
        }
        catch
        {
            await AbortRestoreAsync(fileId, plans).ConfigureAwait(false);
            throw;
        }

        // ---- swap
        foreach (var plan in plans.Where(p => p.Copy))
        {
            File.Move(plan.Part, plan.Dst, true);
        }

        if (!await _inventory.TryTransitionAsync(fileId, StorageTier.Restoring, StorageTier.StsDraining, null, CancellationToken.None).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The state of the file changed during the restore: " + row.StsPath);
        }

        var ids = ParseIds(row.ItemIds);
        await PointItemsAsync(ids, row.StsPath, sidecars.ToDictionary(s => s.Lts, s => s.Sts), CancellationToken.None).ConfigureAwait(false);
        _logger.LogInformation("Restored {Lts} to {Sts}", row.LtsPath, row.StsPath);

        await PointAsync(MoverPoints.RestoreSwapped, job, fileId, total, CancellationToken.None).ConfigureAwait(false);
        _draining[fileId] = 0;
        await ArrRestoreSafeAsync(fileId).ConfigureAwait(false);
        await TryDrainAsync(fileId).ConfigureAwait(false);
        return _inventory.GetByFile(fileId)!;
    }

    // ------------------------------------------------------------------ drain

    /// <summary>
    /// Finishes a swapped move: when no reader holds the old copy, deletes it and moves the file to its final state
    /// (LTS or STS). Also repairs the library item paths. Safe to call repeatedly.
    /// </summary>
    /// <param name="fileId">The file.</param>
    /// <returns>True when the file is no longer draining.</returns>
    public async Task<bool> TryDrainAsync(Guid fileId)
    {
        var row = _inventory.GetByFile(fileId);
        if (row is null || row.Tier is not (StorageTier.LtsDraining or StorageTier.StsDraining))
        {
            _draining.TryRemove(fileId, out _);
            return true;
        }

        var sidecars = _inventory.GetSidecars(row);
        var toLts = row.Tier == StorageTier.LtsDraining;
        var ids = ParseIds(row.ItemIds);
        await PointItemsAsync(ids, toLts ? row.LtsPath : row.StsPath, sidecars.ToDictionary(s => toLts ? s.Sts : s.Lts, s => toLts ? s.Lts : s.Sts), CancellationToken.None, onlyIfDifferent: true).ConfigureAwait(false);

        var oldPaths = sidecars.Select(s => toLts ? s.Sts : s.Lts).Append(toLts ? row.StsPath : row.LtsPath).Where(p => !string.IsNullOrEmpty(p)).ToList();
        if (_readers.Count(oldPaths) > 0)
        {
            return false; // a stream that started before the swap still reads the old copy
        }

        await PointAsync(MoverPoints.DrainDelete, null, fileId, 0, CancellationToken.None).ConfigureAwait(false);
        if (toLts)
        {
            EnsureMarker(row.StsPath, oldPaths);
            foreach (var p in oldPaths)
            {
                TryDelete(p);
            }

            await _inventory.TryTransitionAsync(fileId, StorageTier.LtsDraining, StorageTier.Lts, null, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await DeleteOnLtsAsync(oldPaths, fileId, "drained", row.Bytes, CancellationToken.None).ConfigureAwait(false);
            await _inventory.TryTransitionAsync(fileId, StorageTier.StsDraining, StorageTier.Sts, r =>
            {
                r.LtsPath = string.Empty;
                r.Sidecars = "[]";
            }, CancellationToken.None).ConfigureAwait(false);
        }

        _draining.TryRemove(fileId, out _);
        return true;
    }

    /// <summary>Runs <see cref="TryDrainAsync"/> for every file waiting for readers.</summary>
    /// <returns>The number of files drained.</returns>
    public async Task<int> DrainPendingAsync()
    {
        var n = 0;
        foreach (var id in _draining.Keys.ToArray())
        {
            try
            {
                if (await TryDrainAsync(id).ConfigureAwait(false))
                {
                    n++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Draining {File} failed", id);
            }
        }

        return n;
    }

    // ------------------------------------------------------------------ deferred LTS deletes

    /// <summary>Gets a value indicating whether LTS counts as awake: someone reads it, it was used recently, or the daily window is open.</summary>
    /// <returns>True when a delete would not spin the disk up.</returns>
    public bool IsLtsAwake()
    {
        if (_readers.CountOnDisk(_inventory.LtsPrefix, true) > 0)
        {
            return true;
        }

        if (_readers.LastLtsActivity is { } last && DateTime.UtcNow - last < _options.LtsAwakeWindow)
        {
            return true;
        }

        var s = _options.LtsDeleteWindowStartHour;
        var e = _options.LtsDeleteWindowEndHour;
        if (s >= 0 && e >= 0 && s != e)
        {
            var h = DateTime.Now.Hour;
            return s < e ? h >= s && h < e : h >= s || h < e;
        }

        return false;
    }

    /// <summary>Deletes files on LTS now when the disk is awake, otherwise queues the deletes.</summary>
    /// <param name="paths">The LTS paths.</param>
    /// <param name="fileId">The file they came from.</param>
    /// <param name="reason">replaced or drained.</param>
    /// <param name="bytes">Size for the overview.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task DeleteOnLtsAsync(IEnumerable<string> paths, Guid? fileId, string reason, long bytes, CancellationToken cancellationToken)
    {
        var awake = IsLtsAwake();
        foreach (var path in paths)
        {
            if (awake && TryDelete(path))
            {
                continue;
            }

            await _inventory.QueueLtsDeleteAsync(path, reason, fileId, bytes, cancellationToken).ConfigureAwait(false);
            bytes = 0;
        }
    }

    /// <summary>Runs the queued LTS deletes, only while LTS is awake.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of files deleted.</returns>
    public async Task<int> RunDeferredDeletesAsync(CancellationToken cancellationToken)
    {
        if (DeferredDeletesPaused || !IsLtsAwake())
        {
            return 0;
        }

        var n = 0;
        foreach (var request in await _inventory.GetPendingLtsDeletesAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var owner = _inventory.GetByPath(request.LtsPath);
            var inUse = owner is not null && owner.Tier != StorageTier.Sts && (owner.LtsPath == request.LtsPath || _inventory.GetSidecars(owner).Any(s => s.Lts == request.LtsPath));
            if (inUse || _readers.Count(request.LtsPath) > 0)
            {
                if (inUse)
                {
                    await _inventory.CompleteLtsDeleteAsync(request.Id, cancellationToken).ConfigureAwait(false); // obsolete: the path is live again
                }

                continue;
            }

            if (File.Exists(request.LtsPath))
            {
                _readers.NoteLtsActivity();
            }

            if (TryDelete(request.LtsPath))
            {
                await _inventory.CompleteLtsDeleteAsync(request.Id, cancellationToken).ConfigureAwait(false);
                n++;
            }
        }

        return n;
    }

    // ------------------------------------------------------------------ crash recovery

    /// <summary>
    /// Brings every file out of a transient state after a restart. ARCHIVING/RESTORING: the partial copy is deleted and the
    /// file goes back to STS/LTS (its job is requeued); *_DRAINING: no reader survives a restart, so the old copy is
    /// deleted (LTS deletes are queued) and the file is finalized.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of files recovered.</returns>
    public async Task<int> RecoverAsync(CancellationToken cancellationToken)
    {
        var n = 0;
        foreach (var row in _inventory.All())
        {
            var sidecars = _inventory.GetSidecars(row);
            switch (row.Tier)
            {
                case StorageTier.Archiving:
                    foreach (var p in sidecars.Select(s => s.Lts).Append(row.LtsPath).Where(p => !string.IsNullOrEmpty(p)))
                    {
                        TryDelete(p + PartSuffix);
                        TryDelete(p); // a rename that happened before the swap committed: STS is still authoritative
                    }

                    await _inventory.TryTransitionAsync(row.FileId, StorageTier.Archiving, StorageTier.Sts, r =>
                    {
                        r.LtsPath = string.Empty;
                        r.Sidecars = "[]";
                    }, cancellationToken).ConfigureAwait(false);
                    n++;
                    break;
                case StorageTier.Restoring:
                    foreach (var p in sidecars.Select(s => s.Sts).Append(row.StsPath).Where(p => !string.IsNullOrEmpty(p)))
                    {
                        TryDelete(p + PartSuffix);
                    }

                    await _inventory.TryTransitionAsync(row.FileId, StorageTier.Restoring, StorageTier.Lts, null, cancellationToken).ConfigureAwait(false);
                    n++;
                    break;
                case StorageTier.LtsDraining:
                case StorageTier.StsDraining:
                    await TryDrainAsync(row.FileId).ConfigureAwait(false);
                    n++;
                    break;
            }
        }

        n += await _store.RequeueRunningAsync(cancellationToken).ConfigureAwait(false);
        return n;
    }

    // ------------------------------------------------------------------ arr

    /// <summary>
    /// Retries the arr work that was skipped because the arr was down: the missing snapshot, the unmonitor after an archive,
    /// the re-monitor after a restore. Never throws.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows touched.</returns>
    public async Task<int> ReconcileArrAsync(CancellationToken cancellationToken)
    {
        var n = 0;
        if (Arr is null)
        {
            return 0;
        }

        foreach (var row in _inventory.All().Where(r => r.ArrSnapshot is not null))
        {
            if (_arrRetryAt.TryGetValue(row.FileId, out var at) && at > DateTime.UtcNow)
            {
                continue;
            }

            try
            {
                if (row.Tier is StorageTier.Lts or StorageTier.LtsDraining)
                {
                    n += await UnmonitorSafeAsync(row.FileId).ConfigureAwait(false) ? 1 : 0;
                }
                else if (row.Tier is StorageTier.Sts or StorageTier.StsDraining)
                {
                    n += await ArrRestoreSafeAsync(row.FileId).ConfigureAwait(false) ? 1 : 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Arr reconcile for {File} failed", row.FileId);
            }
        }

        return n;
    }

    // ------------------------------------------------------------------ internals: copy

    private async Task<string?> SnapshotAsync(Guid fileId, Guid[] itemIds, string stsPath, CancellationToken ct)
    {
        var arr = Arr;
        var row = _inventory.GetByFile(fileId);
        var existing = ArrSnapshotJson.Deserialize(row?.ArrSnapshot);
        if (arr is null || existing is { Captured: true })
        {
            return null; // never snapshot over the first one: the arr already looks unmonitored afterwards
        }

        var target = existing?.Target ?? BuildTarget(itemIds, stsPath);
        if (target is null)
        {
            return null;
        }

        ArrSnapshot snapshot;
        try
        {
            snapshot = await arr.SnapshotAsync(target, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Arr snapshot failed; archiving proceeds");
            snapshot = new ArrSnapshot { Captured = false, SkipReason = ArrSkipReason.Unreachable, SkipMessage = ex.Message, CreatedAt = DateTimeOffset.UtcNow, Target = target };
        }

        return ArrSnapshotJson.Serialize(snapshot);
    }

    private ArrTarget? BuildTarget(Guid[] itemIds, string stsPath)
    {
        var item = itemIds.Select(id => _libraryManager.GetItemById(id)).FirstOrDefault(i => i is not null);
        if (item is Episode episode)
        {
            var series = _libraryManager.GetItemById(episode.SeriesId);
            int? tvdb = int.TryParse(series?.GetProviderId(MetadataProvider.Tvdb), out var t) ? t : null;
            var refs = new List<ArrEpisodeRef>();
            foreach (var id in itemIds)
            {
                if (_libraryManager.GetItemById(id) is Episode e && e.IndexNumber is { } first)
                {
                    for (var i = first; i <= (e.IndexNumberEnd ?? first); i++)
                    {
                        refs.Add(new ArrEpisodeRef(e.ParentIndexNumber ?? 0, i));
                    }
                }
            }

            return ArrTarget.EpisodeFiles([stsPath], tvdb, refs);
        }

        if (item is Video video)
        {
            int? tmdb = int.TryParse(video.GetProviderId(MetadataProvider.Tmdb), out var m) ? m : null;
            return ArrTarget.Movie(stsPath, tmdb, video.GetProviderId(MetadataProvider.Imdb));
        }

        return null;
    }

    private async Task<bool> UnmonitorSafeAsync(Guid fileId)
    {
        var arr = Arr;
        var row = _inventory.GetByFile(fileId);
        var snapshot = ArrSnapshotJson.Deserialize(row?.ArrSnapshot);
        if (arr is null || row is null || snapshot is null)
        {
            return false;
        }

        _arrRetryAt[fileId] = DateTime.UtcNow + _options.ArrRetryInterval;
        try
        {
            if (!snapshot.Captured)
            {
                if (snapshot.Target is null)
                {
                    return false;
                }

                snapshot = await arr.SnapshotAsync(snapshot.Target).ConfigureAwait(false); // a skipped snapshot is retried, the first captured one never
                await PersistSnapshotAsync(fileId, snapshot).ConfigureAwait(false);
                if (!snapshot.Captured)
                {
                    return false;
                }
            }

            if (snapshot.Unmonitored)
            {
                _arrRetryAt.TryRemove(fileId, out _);
                return false;
            }

            var result = await arr.UnmonitorAsync(snapshot).ConfigureAwait(false);
            if (result.Outcome == ArrOutcome.Done)
            {
                await PersistSnapshotAsync(fileId, result.Snapshot with { Unmonitored = true }).ConfigureAwait(false);
                _arrRetryAt.TryRemove(fileId, out _);
                return true;
            }

            _logger.LogInformation("Arr unmonitor skipped for {File}: {Reason}; retried later", fileId, result.Message ?? result.Reason?.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Arr unmonitor for {File} failed; retried later", fileId);
        }

        return false;
    }

    private async Task<bool> ArrRestoreSafeAsync(Guid fileId)
    {
        var arr = Arr;
        var row = _inventory.GetByFile(fileId);
        var snapshot = ArrSnapshotJson.Deserialize(row?.ArrSnapshot);
        if (row is null || row.ArrSnapshot is null)
        {
            return false;
        }

        if (snapshot is null || !snapshot.Captured || !snapshot.Unmonitored)
        {
            await _inventory.MutateAsync(fileId, r => r.ArrSnapshot = null, CancellationToken.None).ConfigureAwait(false); // nothing was changed in the arr
            return false;
        }

        if (arr is null)
        {
            return false;
        }

        _arrRetryAt[fileId] = DateTime.UtcNow + _options.ArrRetryInterval;
        try
        {
            var result = await arr.RestoreAsync(snapshot).ConfigureAwait(false);
            if (result.Outcome == ArrOutcome.Done)
            {
                await _inventory.MutateAsync(fileId, r => r.ArrSnapshot = null, CancellationToken.None).ConfigureAwait(false);
                _arrRetryAt.TryRemove(fileId, out _);
                return true;
            }

            _logger.LogInformation("Arr restore skipped for {File}: {Reason}; retried later", fileId, result.Message ?? result.Reason?.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Arr restore for {File} failed; retried later", fileId);
        }

        return false;
    }

    private Task PersistSnapshotAsync(Guid fileId, ArrSnapshot snapshot)
        => _inventory.MutateAsync(fileId, r => r.ArrSnapshot = ArrSnapshotJson.Serialize(snapshot), CancellationToken.None);

    // ------------------------------------------------------------------ internals: files

    private sealed class CopyPlan
    {
        public CopyPlan(string src, string dst)
        {
            Src = src;
            Dst = dst;
        }

        public string Src { get; }

        public string Dst { get; }

        public string Part => Dst + PartSuffix;

        public bool Copy { get; set; } = true;

        public string? SrcHash { get; set; }
    }

    private async Task<List<CopyPlan>> PlanCopiesAsync(List<(string Src, string Dst)> pairs, string? resolution, CancellationToken ct)
    {
        var plans = new List<CopyPlan>();
        var conflicts = new List<string>();
        foreach (var (src, dst) in pairs)
        {
            var plan = new CopyPlan(src, dst);
            plans.Add(plan);
            TryDelete(plan.Part); // a partial copy of an earlier attempt
            if (!File.Exists(dst))
            {
                continue;
            }

            var srcLen = new FileInfo(src).Length;
            if (new FileInfo(dst).Length == srcLen)
            {
                plan.SrcHash = await HashAsync(src, ct).ConfigureAwait(false);
                if (string.Equals(plan.SrcHash, await HashAsync(dst, ct).ConfigureAwait(false), StringComparison.Ordinal))
                {
                    plan.Copy = false; // identical: the earlier copy (or a crash leftover) is as good as a new one
                    continue;
                }
            }

            switch (resolution)
            {
                case "keep-source":
                    break; // the verified copy replaces the destination at the swap
                case "keep-destination":
                    plan.Copy = false;
                    break;
                default:
                    conflicts.Add(Path.GetFileName(dst));
                    break;
            }
        }

        if (conflicts.Count > 0)
        {
            throw new MoverConflictException("Destination already exists: " + string.Join(", ", conflicts.Take(5)));
        }

        return plans;
    }

    private async Task CopyAndVerifyAsync(List<CopyPlan> plans, ArchiveJob? job, Guid fileId, long total, string copyingPoint, string copiedPoint, string verifiedPoint, CancellationToken ct)
    {
        long done = 0;
        var lastReport = Stopwatch.StartNew();
        async Task Progress(long delta)
        {
            done += delta;
            if (job is not null && lastReport.ElapsedMilliseconds > 250)
            {
                lastReport.Restart();
                await _store.SetProgressAsync(job.Id, done, total).ConfigureAwait(false);
            }

            await PointAsync(copyingPoint, job, fileId, done, ct, hookOnly: true).ConfigureAwait(false);
        }

        if (job is not null)
        {
            await _store.SetProgressAsync(job.Id, 0, total).ConfigureAwait(false);
        }

        foreach (var plan in plans.Where(p => p.Copy))
        {
            plan.SrcHash = await CopyAsync(plan.Src, plan.Part, Progress, ct).ConfigureAwait(false);
        }

        await PointAsync(copiedPoint, job, fileId, done, ct).ConfigureAwait(false);

        foreach (var plan in plans.Where(p => p.Copy))
        {
            // verify: a second streamed hash of what is on disk now
            if (new FileInfo(plan.Part).Length != new FileInfo(plan.Src).Length)
            {
                throw new MoverVerifyException("Size mismatch after copying " + Path.GetFileName(plan.Src));
            }

            var copyHash = await HashAsync(plan.Part, ct).ConfigureAwait(false);
            if (!string.Equals(copyHash, plan.SrcHash, StringComparison.Ordinal))
            {
                throw new MoverVerifyException("SHA-256 mismatch after copying " + Path.GetFileName(plan.Src));
            }
        }

        if (job is not null)
        {
            await _store.SetProgressAsync(job.Id, total, total).ConfigureAwait(false);
        }

        await PointAsync(verifiedPoint, job, fileId, done, ct).ConfigureAwait(false);
    }

    private async Task<string> CopyAsync(string src, string dstPart, Func<long, Task> progress, CancellationToken ct)
    {
        var size = Math.Max(4096, _options.CopyBufferBytes);
        var buffer = new byte[size];
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (var output = new FileStream(dstPart, FileMode.Create, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous))
        {
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, size), ct).ConfigureAwait(false)) > 0)
            {
                sha.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                await progress(read).ConfigureAwait(false);
                await ThrottleAsync(read, ct).ConfigureAwait(false);
            }

            await output.FlushAsync(ct).ConfigureAwait(false);
#pragma warning disable CA1849 // flush to the platter, not just the OS cache: the verify must read what is really there
            output.Flush(true);
#pragma warning restore CA1849
        }

        // keep the modification time of the source, as rsync -a did: a restored file must not look changed to the next library scan
        File.SetLastWriteTimeUtc(dstPart, File.GetLastWriteTimeUtc(src));
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private async Task<string> HashAsync(string path, CancellationToken ct)
    {
        var buffer = new byte[Math.Max(4096, _options.CopyBufferBytes)];
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            await ThrottleAsync(read, ct).ConfigureAwait(false);
        }

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private async Task ThrottleAsync(int bytes, CancellationToken ct)
    {
        var limit = _options.ThrottleWhileStreamingBytesPerSecond;
        var limited = limit > 0 && _readers.Total > 0;
        if (limited != _throttled)
        {
            _throttled = limited;
            _throttleBytes = 0;
            _throttleStart = _throttleClock.Elapsed.TotalSeconds;
        }

        if (!limited)
        {
            return;
        }

        _throttleBytes += bytes;
        var due = _throttleStart + ((double)_throttleBytes / limit);
        var wait = due - _throttleClock.Elapsed.TotalSeconds;
        if (wait > 0.005)
        {
            await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
        }
    }

    private async Task PointAsync(string name, ArchiveJob? job, Guid fileId, long done, CancellationToken ct, bool hookOnly = false)
    {
        if (name.StartsWith("archive", StringComparison.Ordinal) || name.StartsWith("restore", StringComparison.Ordinal) || name.StartsWith("drain", StringComparison.Ordinal))
        {
            _readers.NoteLtsActivity();
        }

        var hook = PausePoint;
        if (hook is not null)
        {
            await hook(new MoverPoint(name, job, fileId, done), ct).ConfigureAwait(false);
        }
    }

    private async Task AbortArchiveAsync(Guid fileId, List<CopyPlan> plans)
    {
        foreach (var plan in plans.Where(p => p.Copy))
        {
            TryDelete(plan.Part);
        }

        await _inventory.TryTransitionAsync(fileId, StorageTier.Archiving, StorageTier.Sts, r =>
        {
            r.LtsPath = string.Empty;
            r.Sidecars = "[]";
        }, CancellationToken.None).ConfigureAwait(false);
        _logger.LogInformation("Archive of {File} aborted; it stays on STS", fileId);
    }

    private async Task AbortRestoreAsync(Guid fileId, List<CopyPlan> plans)
    {
        foreach (var plan in plans.Where(p => p.Copy))
        {
            TryDelete(plan.Part);
        }

        await _inventory.TryTransitionAsync(fileId, StorageTier.Restoring, StorageTier.Lts, null, CancellationToken.None).ConfigureAwait(false);
        _logger.LogInformation("Restore of {File} aborted; it stays on LTS", fileId);
    }

    private async Task DropPendingDeletesAsync(IEnumerable<string> ltsPaths, CancellationToken ct)
    {
        var set = ltsPaths.ToHashSet(StringComparer.Ordinal);
        foreach (var request in await _inventory.GetPendingLtsDeletesAsync(ct).ConfigureAwait(false))
        {
            if (set.Contains(request.LtsPath))
            {
                await _inventory.CompleteLtsDeleteAsync(request.Id, ct).ConfigureAwait(false); // the path is about to be used again
            }
        }
    }

    private async Task PointItemsAsync(IEnumerable<Guid> itemIds, string newPath, IReadOnlyDictionary<string, string> sidecarMap, CancellationToken ct, bool onlyIfDifferent = false)
    {
        foreach (var itemId in itemIds)
        {
            var item = _libraryManager.GetItemById(itemId);
            if (item is null)
            {
                _logger.LogWarning("Item {Item} of a moved file no longer exists", itemId);
                continue;
            }

            if (onlyIfDifferent && string.Equals(item.Path, newPath, StringComparison.Ordinal))
            {
                continue;
            }

            item.Path = newPath;
            _preparation.RewriteExternalSubtitlePaths(itemId, sidecarMap, ct);

            // through the library manager, not raw SQL: LibraryManager caches Video instances, so a raw DB write would leave
            // a stale Path in memory. ItemUpdateType.None keeps the refresh pipeline out of it.
            await _libraryManager.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.None, ct).ConfigureAwait(false);
        }
    }

    private void EnsureMarker(string stsPath, IReadOnlyCollection<string> leaving)
    {
        var dir = Path.GetDirectoryName(stsPath);
        if (dir is null || !Directory.Exists(dir))
        {
            return;
        }

        var others = Directory.EnumerateFileSystemEntries(dir).Where(e => !leaving.Contains(e) && Path.GetFileName(e) != MarkerFileName);
        if (!others.Any())
        {
            File.WriteAllText(Path.Combine(dir, MarkerFileName), string.Empty); // the folder survives the scan with its season/series
        }
    }

    private IEnumerable<string> FindSidecars(string stsPath)
    {
        var dir = Path.GetDirectoryName(stsPath)!;
        var baseName = Path.GetFileNameWithoutExtension(stsPath);
        return Directory.EnumerateFiles(dir)
            .Where(f =>
            {
                var name = Path.GetFileName(f);
                return f != stsPath
                    && name.Length > baseName.Length
                    && name.StartsWith(baseName, StringComparison.Ordinal)
                    && name[baseName.Length] is '.' or '-'
                    && !MediaExtensions.Contains(Path.GetExtension(name))
                    && !name.EndsWith(PartSuffix, StringComparison.Ordinal);
            })
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
    }

    private IEnumerable<string> SidecarPaths(StorageTier? row, string path)
        => row is null ? [path] : _inventory.GetSidecars(row).Select(s => s.Sts).Append(row.StsPath);

    private bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            // already gone with its folder (a .jbpart renamed into place, an emptied folder): nothing to delete
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete {Path}", path);
            return false;
        }
    }

    private static Guid[] ParseIds(string json) => JsonSerializer.Deserialize<Guid[]>(json) ?? [];
}
