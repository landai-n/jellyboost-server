using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using Jellyboost.Data.Entities;
using Jellyfin.Extensions.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyboost.Archive.Api;

/// <summary>Admin API of the built-in archive (tiered storage).</summary>
[ApiController]
[Route("Jellyboost/Archive")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
public class ArchiveController : ControllerBase
{
    private readonly ArchiveInventory _inventory;
    private readonly ArchiveJobStore _store;
    private readonly ArchiveRequestPlanner _planner;
    private readonly ArchiveMover _mover;
    private readonly FileReaderRegistry _readers;
    private readonly IArchiveDiskInfo _disk;
    private readonly ArchiveOptions _options;
    private readonly ILibraryManager _libraryManager;
    private readonly ArchivePolicy _policy;
    private readonly ArchiveReconciler _reconciler;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveController"/> class.
    /// </summary>
    /// <param name="inventory">The inventory.</param>
    /// <param name="store">The job store.</param>
    /// <param name="planner">The planner.</param>
    /// <param name="mover">The mover.</param>
    /// <param name="readers">The reader registry.</param>
    /// <param name="disk">The disk info.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="policy">The automatic archiving policy.</param>
    /// <param name="reconciler">The inventory reconciler.</param>
    /// <param name="options">The archive options.</param>
    public ArchiveController(
        ArchiveInventory inventory,
        ArchiveJobStore store,
        ArchiveRequestPlanner planner,
        ArchiveMover mover,
        FileReaderRegistry readers,
        IArchiveDiskInfo disk,
        ILibraryManager libraryManager,
        ArchivePolicy policy,
        ArchiveReconciler reconciler,
        ArchiveOptions options)
    {
        _options = options;
        _inventory = inventory;
        _store = store;
        _planner = planner;
        _mover = mover;
        _readers = readers;
        _disk = disk;
        _libraryManager = libraryManager;
        _policy = policy;
        _reconciler = reconciler;
    }

    /// <summary>Gets the state of the archive: space, file and job counts, the current job and whether the mover is throttled.</summary>
    /// <response code="200">Status returned.</response>
    /// <returns>The status.</returns>
    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<JellyboostArchiveStatus>> GetStatus()
    {
        var status = new JellyboostArchiveStatus { Enabled = _inventory.IsEnabled };
        if (!_inventory.IsEnabled)
        {
            return status;
        }

        status.Lts = new JellyboostArchiveVolume { Path = _inventory.LtsPrefix, Paths = [_inventory.LtsPrefix], TotalBytes = _disk.GetTotalBytes(_inventory.LtsPrefix), FreeBytes = _disk.GetFreeBytes(_inventory.LtsPrefix) };

        // library folders on one disk are one volume: shown once, with all its folders
        status.Sts = _libraryManager.GetVirtualFolders()
            .SelectMany(f => f.Locations ?? [])
            .Distinct()
            .Order(StringComparer.Ordinal)
            .GroupBy(_disk.GetVolumeId, StringComparer.Ordinal)
            .Select(g => new JellyboostArchiveVolume { Path = g.First(), Paths = g.ToArray(), TotalBytes = _disk.GetTotalBytes(g.First()), FreeBytes = _disk.GetFreeBytes(g.First()) })
            .ToArray();
        foreach (var state in StorageTier.AllStates)
        {
            status.FileStates[state] = 0;
        }

        foreach (var row in _inventory.All())
        {
            status.FileStates[row.Tier]++;
        }

        // the inventory only holds files archived at least once: every other video of the library is on STS too.
        // Counted from the database, so neither disk is touched.
        var videos = _libraryManager.GetCount(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode], IsVirtualItem = false, Recursive = true });
        var elsewhere = status.FileStates.Where(kv => kv.Key != StorageTier.Sts).Sum(kv => kv.Value);
        status.FileStates[StorageTier.Sts] = Math.Max(status.FileStates[StorageTier.Sts], videos - elsewhere);

        status.JobStates = await _store.CountByStateAsync().ConfigureAwait(false);
        foreach (var state in new[] { ArchiveJob.Queued, ArchiveJob.Running, ArchiveJob.Paused, ArchiveJob.Done, ArchiveJob.Cancelled, ArchiveJob.Failed })
        {
            status.JobStates.TryAdd(state, 0);
        }

        if (_mover.CurrentJobId != Guid.Empty && await _store.GetAsync(_mover.CurrentJobId).ConfigureAwait(false) is { } current)
        {
            status.CurrentJob = Map(current);
        }

        status.Throttled = _mover.Throttled;
        status.LtsAwake = _mover.IsLtsAwake();
        status.PendingLtsDeletes = (await _inventory.GetPendingLtsDeletesAsync(HttpContext.RequestAborted).ConfigureAwait(false)).Count;
        status.ActiveReaders = _readers.Total;
        await FillWaitingForSpaceAsync(status).ConfigureAwait(false);
        status.Warnings = _reconciler.Warnings.Select(w => new JellyboostArchiveWarning { Kind = w.Kind, FileId = w.FileId, Path = w.Path, Message = w.Message, At = w.At }).ToArray();
        return status;
    }

    private async Task FillWaitingForSpaceAsync(JellyboostArchiveStatus status)
    {
        var waiting = (await _store.ActiveAsync(HttpContext.RequestAborted).ConfigureAwait(false))
            .Where(j => j.State == ArchiveJob.Queued && j.Kind == ArchiveJob.KindArchive && j.DeferReason == ArchiveJob.DeferLtsSpace)
            .ToList();
        if (waiting.Count == 0)
        {
            return;
        }

        // statfs of the archive volume, which wakes nothing
        var free = status.Lts?.FreeBytes ?? long.MaxValue;
        long? usable = free == long.MaxValue ? null : Math.Max(0, free - _options.LtsFreeSpaceMarginBytes);
        var needed = waiting.Sum(j => j.BytesTotal);
        status.WaitingForSpace = new JellyboostArchiveWaitingForSpace { Jobs = waiting.Count, BytesNeeded = needed, FreeBytes = usable };
        status.LtsFull = usable is { } u && u < needed;
    }

    /// <summary>Gets the archive jobs, newest first.</summary>
    /// <param name="state">Optional state filter: queued, running, paused, done, cancelled or failed.</param>
    /// <param name="startIndex">The index of the first job.</param>
    /// <param name="limit">The maximum number of jobs (at most 500).</param>
    /// <response code="200">Jobs returned.</response>
    /// <returns>A page of jobs.</returns>
    [HttpGet("Jobs")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<JellyboostArchiveJobPage>> GetJobs([FromQuery] string? state, [FromQuery] int startIndex = 0, [FromQuery] int limit = 100)
    {
        var (jobs, total) = await _store.ListAsync(state, Math.Max(0, startIndex), Math.Clamp(limit, 1, 500), HttpContext.RequestAborted).ConfigureAwait(false);
        return new JellyboostArchiveJobPage { Items = jobs.Select(Map).ToArray(), TotalRecordCount = total, StartIndex = startIndex };
    }

    /// <summary>Queues the archiving of a movie (with its alternate versions), series, season or episode: one job per media file.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="resolution">Optional keep-source or keep-destination, to resolve a destination conflict of an earlier failed attempt.</param>
    /// <response code="200">Jobs queued.</response>
    /// <response code="404">Item not found.</response>
    /// <response code="409">The item type cannot be archived.</response>
    /// <returns>What was queued.</returns>
    [HttpPost("Items/{itemId}/Archive")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<JellyboostArchiveRequestResult>> Archive([FromRoute, Required] Guid itemId, [FromQuery] string? resolution)
        => RequestAsync(itemId, ArchiveJob.KindArchive, resolution);

    /// <summary>Queues the restore of a movie (with its alternate versions), series, season or episode: one job per archived media file.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="resolution">Optional keep-source or keep-destination, to resolve a destination conflict of an earlier failed attempt.</param>
    /// <response code="200">Jobs queued.</response>
    /// <response code="404">Item not found.</response>
    /// <response code="409">The item type cannot be restored.</response>
    /// <returns>What was queued.</returns>
    [HttpPost("Items/{itemId}/Restore")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<JellyboostArchiveRequestResult>> Restore([FromRoute, Required] Guid itemId, [FromQuery] string? resolution)
        => RequestAsync(itemId, ArchiveJob.KindRestore, resolution);

    /// <summary>Cancels a job. A running job stops, deletes its partial copy and leaves the file where it was.</summary>
    /// <param name="id">The job.</param>
    /// <response code="204">Job cancelled.</response>
    /// <response code="404">Job not found.</response>
    /// <response code="409">The job already ended.</response>
    /// <returns>An empty result.</returns>
    [HttpDelete("Jobs/{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> CancelJob([FromRoute, Required] Guid id)
    {
        if (await _store.GetAsync(id).ConfigureAwait(false) is null)
        {
            return NotFound();
        }

        return await _store.CancelAsync(id, "Cancelled by an administrator").ConfigureAwait(false) ? NoContent() : Conflict("The job already ended.");
    }

    /// <summary>
    /// Deletes an archived movie or episode: its archive copy and sidecars are queued for deletion (they go in the next batch
    /// while the archive disk is awake, it is never woken for this), its inventory row is removed, the folder left on the
    /// library disk with only the archive marker in it goes, and the library forgets the item (its user data stays, detached,
    /// and comes back with a file of the same title). For a title kept twice: archived, and a newer copy in the library.
    /// </summary>
    /// <param name="itemId">The movie or episode.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <response code="204">Deleted.</response>
    /// <response code="404">Item not found.</response>
    /// <response code="409">Not an archived movie or episode, or its file is moving.</response>
    /// <returns>An empty result.</returns>
    [HttpDelete("Items/{itemId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteArchived([FromRoute, Required] Guid itemId, CancellationToken cancellationToken)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return NotFound();
        }

        if (item is not (MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Episode))
        {
            return Conflict("Only a movie or an episode can be deleted here.");
        }

        var row = _inventory.GetByItem(itemId);
        if (row is null || row.Tier != StorageTier.Lts)
        {
            return Conflict(row is null || row.Tier == StorageTier.Sts
                ? "The item is not archived; delete library files with Jellyfin's own delete."
                : $"The file is moving ({row.Tier}); try again once it has settled.");
        }

        await _inventory.QueueLtsDeleteAsync(row.LtsPath, "deleted", row.FileId, row.Bytes, cancellationToken).ConfigureAwait(false);
        foreach (var sidecar in _inventory.GetSidecars(row).Select(s => s.Lts).Where(p => !string.IsNullOrEmpty(p)))
        {
            await _inventory.QueueLtsDeleteAsync(sidecar, "deleted", row.FileId, 0, cancellationToken).ConfigureAwait(false);
        }

        await _inventory.RemoveAsync(row.FileId, cancellationToken).ConfigureAwait(false);
        RemoveMarkerFolder(Path.GetDirectoryName(row.StsPath));
        _libraryManager.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false, DeleteFromExternalProvider = false });
        return NoContent();
    }

    /// <summary>Gets the tier of each media file below an item.</summary>
    /// <param name="itemId">The item (movie, series, season or episode).</param>
    /// <response code="200">Tiers returned.</response>
    /// <response code="404">Item not found.</response>
    /// <response code="409">The item type has no media files of its own.</response>
    /// <returns>The tiers.</returns>
    [HttpGet("Items/{itemId}/Tier")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<JellyboostArchiveItemTier> GetTier([FromRoute, Required] Guid itemId)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return NotFound();
        }

        if (!ArchiveRequestPlanner.IsSupported(item))
        {
            return Conflict("Only movies, series, seasons and episodes have a tier.");
        }

        var files = _planner.Expand(item).Select(f =>
        {
            var row = _inventory.GetByFile(f.FileId) ?? _inventory.GetByItem(f.ItemId);
            return new JellyboostArchiveFileTier
            {
                FileId = f.FileId,
                ItemId = f.ItemId,
                Title = f.Title,
                Tier = row?.Tier ?? StorageTier.Sts,
                ServedFromLts = row?.ServedFromLts == true,
                Bytes = row?.Bytes ?? 0,
                StsPath = row?.StsPath ?? _libraryManager.GetItemById(f.ItemId)?.Path,
                LtsPath = string.IsNullOrEmpty(row?.LtsPath) ? null : row.LtsPath,
                MovedAt = row?.MovedAt,
                LastAccess = row?.LastAccess,
            };
        }).ToArray();

        var tiers = files.Select(f => f.Tier).Distinct().ToArray();
        var summary = tiers.Length == 0 || tiers.All(t => t == StorageTier.Sts)
            ? StorageTier.Sts
            : tiers.All(t => t == StorageTier.Lts) ? StorageTier.Lts
            : tiers.Any(t => t is StorageTier.Archiving or StorageTier.Restoring or StorageTier.LtsDraining or StorageTier.StsDraining) ? "MOVING" : "MIXED";
        return new JellyboostArchiveItemTier { ItemId = itemId, Summary = summary, Files = files };
    }

    /// <summary>Dry run of the automatic archiving policy: what a run would archive now and, on request, what it leaves alone and why. Works whether or not the policy is enabled.</summary>
    /// <param name="includeExcluded">Also list the movies and seasons that were left alone, with the reason (at most 1000).</param>
    /// <response code="200">Preview returned.</response>
    /// <response code="400">Archiving is not enabled.</response>
    /// <returns>The preview.</returns>
    [HttpGet("Policy/Preview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<JellyboostArchivePolicyPreview>> GetPolicyPreview([FromQuery] bool includeExcluded = false)
    {
        if (!_inventory.IsEnabled)
        {
            return BadRequest("Archiving is not enabled.");
        }

        var evaluation = await _policy.PreviewAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        var settings = evaluation.Settings;
        return new JellyboostArchivePolicyPreview
        {
            Enabled = settings.Enabled,
            MinAgeDays = settings.MinAgeDays,
            UnplayedDays = settings.UnplayedDays,
            Mode = settings.Mode,
            TargetFreePercent = settings.TargetFreePercent,
            Candidates = evaluation.Candidates.Select(Map).ToArray(),
            TotalBytes = evaluation.Candidates.Sum(c => c.Bytes),
            Excluded = includeExcluded ? evaluation.Excluded.Take(1000).Select(Map).ToArray() : [],
            ExcludedCount = evaluation.Excluded.Count,
            AlreadyArchived = evaluation.AlreadyArchived,
        };
    }

    /// <summary>Runs the automatic archiving policy now: queues the archive jobs of the preview's candidates, at policy priority. Only when the policy is enabled.</summary>
    /// <response code="200">Jobs queued.</response>
    /// <response code="400">Archiving is not enabled.</response>
    /// <response code="409">The policy is not enabled.</response>
    /// <returns>What was queued.</returns>
    [HttpPost("Policy/Run")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<JellyboostArchivePolicyRunResult>> RunPolicy()
    {
        if (!_inventory.IsEnabled)
        {
            return BadRequest("Archiving is not enabled.");
        }

        var result = await _policy.RunAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        if (!result.Ran)
        {
            return Conflict("The archiving policy is not enabled.");
        }

        return new JellyboostArchivePolicyRunResult
        {
            Items = result.Evaluation.Candidates.Count,
            JobsQueued = result.JobsQueued,
            TotalBytes = result.Evaluation.Candidates.Sum(c => c.Bytes),
            Candidates = result.Evaluation.Candidates.Select(Map).ToArray(),
        };
    }

    private static JellyboostArchivePolicyItem Map(PolicyUnit u) => new()
    {
        Kind = u.Kind,
        ItemId = u.ItemId,
        SeriesId = u.SeriesId,
        Title = u.Title,
        Files = u.Files.Count,
        Bytes = u.Bytes,
        AddedAt = u.AddedAt,
        LastPlayedAt = u.LastPlayedAt,
        LastAccessAt = u.LastAccessAt,
        Reason = u.Reason,
        Detail = u.Detail,
    };

    private static JellyboostArchiveJob Map(ArchiveJob j) => new()
    {
        Id = j.Id,
        RequestId = j.RequestId,
        Kind = j.Kind,
        FileId = j.FileId,
        ItemId = j.ItemId,
        Title = j.Title,
        Origin = j.Origin,
        Priority = j.Priority,
        State = j.State,
        BytesDone = j.BytesDone,
        BytesTotal = j.BytesTotal,
        Attempts = j.Attempts,
        LastError = j.LastError,
        DeferReason = j.DeferReason,
        Conflict = j.Conflict,
        Resolution = j.Resolution,
        CreatedAt = j.CreatedAt,
        StartedAt = j.StartedAt,
        FinishedAt = j.FinishedAt,
        NextAttemptAt = j.NextAttemptAt,
    };

    private async Task<ActionResult<JellyboostArchiveRequestResult>> RequestAsync(Guid itemId, string kind, string? resolution)
    {
        if (!_inventory.IsEnabled)
        {
            return BadRequest("Archiving is not enabled.");
        }

        if (resolution is not null && resolution is not ("keep-source" or "keep-destination"))
        {
            return BadRequest("resolution must be keep-source or keep-destination.");
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return NotFound();
        }

        if (!ArchiveRequestPlanner.IsSupported(item))
        {
            return Conflict("Only movies, series, seasons and episodes can be moved.");
        }

        Guid? userId = Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var u) ? u : null;
        var outcomes = await _planner.EnqueueAsync(item, kind, ArchiveJob.OriginManual, userId, resolution, HttpContext.RequestAborted).ConfigureAwait(false);
        return new JellyboostArchiveRequestResult
        {
            ItemId = itemId,
            Kind = kind,
            Files = outcomes.Count,
            Queued = outcomes.Count(o => o.Outcome == "queued"),
            Merged = outcomes.Count(o => o.Outcome == "merged"),
            AlreadyDone = outcomes.Count(o => o.Outcome is "already-archived" or "already-on-sts"),
            Cancelled = outcomes.Count(o => o.Outcome == "cancelled-archive"),
            Jobs = outcomes.Where(o => o.Job is not null).Select(o => Map(o.Job!)).ToArray(),
        };
    }

    /// <summary>Removes a library folder that holds nothing but the archive marker (never a library root).</summary>
    /// <param name="directory">The folder.</param>
    private void RemoveMarkerFolder(string? directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)
            || _libraryManager.GetVirtualFolders().SelectMany(f => f.Locations ?? [])
                .Any(l => string.Equals(Path.TrimEndingDirectorySeparator(l), Path.TrimEndingDirectorySeparator(directory), StringComparison.Ordinal)))
        {
            return;
        }

        try
        {
            var entries = Directory.EnumerateFileSystemEntries(directory).ToArray();
            if (entries.All(e => Path.GetFileName(e) == ArchiveService.MarkerFileName))
            {
                foreach (var marker in entries)
                {
                    System.IO.File.Delete(marker);
                }

                Directory.Delete(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // an untidy folder is harmless: Jellyfin shows no item for it
        }
    }
}
