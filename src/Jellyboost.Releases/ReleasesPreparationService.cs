using System.Collections.Concurrent;
using System.Text.Json;
using Jellyboost.Archive;
using Jellyboost.Archive.Arr;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Releases;

/// <summary>
/// Runs the pending searches (<c>ReleasesPendingSearches</c>): "search for a better version" on a title whose files are on the
/// archive disk. The files are restored through the archive's own queue (manual origin, so the policy's idle rule does not move
/// them back at once); the mover re-monitors the title in the arr and rescans it when it restores a file. Once every file is back
/// on the library disk this service makes sure the arr imports it (one rescan of the title) and polls arr-releases, with a growing
/// delay and a timeout, until it knows the files. Then the walk starts, with library (STS) paths only. Nothing here reads or names
/// an archive path: the only access to the archive disk is the mover's.
/// </summary>
public sealed class ReleasesPreparationService : BackgroundService, IReleasesPreparation
{
    private readonly ConcurrentDictionary<Guid, ReleasesPendingSearch> _pending = new();
    private readonly ConcurrentDictionary<Guid, (int Attempt, DateTime Next, DateTime LastReleasesRescan, bool ArrRescanned)> _waiting = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly JellyboostDatabase _database;
    private readonly IReleasesFileSource _files;
    private readonly IReleasesClient _client;
    private readonly ILibraryManager _library;
    private readonly ArchiveRequestPlanner _planner;
    private readonly ArchiveJobStore _store;
    private readonly ArchiveInventory _inventory;
    private readonly ArchiveWorker _worker;
    private readonly ReleasesPreparationOptions _options;
    private readonly ILogger<ReleasesPreparationService> _logger;
    private readonly IArrArchiveClient? _arr;
    private readonly ArrPathMapper? _paths;
    private readonly TimeProvider _time;
    private volatile bool _loaded;

    /// <summary>Initializes a new instance of the <see cref="ReleasesPreparationService"/> class.</summary>
    /// <param name="database">The Jellyboost database.</param>
    /// <param name="files">The file source.</param>
    /// <param name="client">The arr-releases client.</param>
    /// <param name="library">The library.</param>
    /// <param name="planner">The archive planner (queues the restores).</param>
    /// <param name="store">The archive job store.</param>
    /// <param name="inventory">The archive inventory.</param>
    /// <param name="worker">The archive worker (startup recovery).</param>
    /// <param name="options">The timing.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="arr">The Radarr/Sonarr client, when registered.</param>
    /// <param name="paths">The path mapper, when registered.</param>
    /// <param name="time">The clock.</param>
    public ReleasesPreparationService(
        JellyboostDatabase database,
        IReleasesFileSource files,
        IReleasesClient client,
        ILibraryManager library,
        ArchiveRequestPlanner planner,
        ArchiveJobStore store,
        ArchiveInventory inventory,
        ArchiveWorker worker,
        ReleasesPreparationOptions options,
        ILogger<ReleasesPreparationService> logger,
        IArrArchiveClient? arr = null,
        ArrPathMapper? paths = null,
        TimeProvider? time = null)
    {
        _database = database;
        _files = files;
        _client = client;
        _library = library;
        _planner = planner;
        _store = store;
        _inventory = inventory;
        _worker = worker;
        _options = options;
        _logger = logger;
        _arr = arr;
        _paths = paths;
        _time = time ?? TimeProvider.System;
        _store.Changed += Wake;
    }

    /// <inheritdoc />
    public PreparationState? Get(Guid itemId) => _pending.TryGetValue(itemId, out var p) ? new PreparationState(p.Phase) : null;

    /// <inheritdoc />
    public async Task<bool> BeginAsync(Guid itemId, IReadOnlyList<ReleasesFile> files, Guid? userId, CancellationToken ct)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_pending.ContainsKey(itemId))
            {
                return false;
            }

            var jobs = await QueueRestoresAsync(files.Where(f => f.Archived).ToList(), userId, ct).ConfigureAwait(false);
            var now = _time.GetUtcNow().UtcDateTime;
            var row = new ReleasesPendingSearch
            {
                ItemId = itemId,
                UserId = userId,
                Phase = ReleasesPendingSearch.PhaseRestoring,
                CreatedAt = now,
                UpdatedAt = now,
                JobIds = JsonSerializer.Serialize(jobs),
            };
            await SaveAsync(row, ct).ConfigureAwait(false);
            _pending[itemId] = row;
            _logger.LogInformation("Search for a better version of {Item} waits for {Files} restored file(s)", itemId, files.Count(f => f.Archived));
        }
        finally
        {
            _gate.Release();
        }

        Wake();
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> CancelAsync(Guid itemId, CancellationToken ct)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        ReleasesPendingSearch? row;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_pending.TryRemove(itemId, out row))
            {
                return false;
            }

            _waiting.TryRemove(itemId, out _);
            await DeleteAsync(itemId, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        // a restore that has not started is not wanted any more; one that runs or is done is left alone
        foreach (var id in ParseJobs(row.JobIds))
        {
            if (await _store.GetAsync(id, CancellationToken.None).ConfigureAwait(false) is { State: ArchiveJob.Queued })
            {
                await _store.CancelAsync(id, "The search for a better version was cancelled", CancellationToken.None).ConfigureAwait(false);
            }
        }

        _logger.LogInformation("Search for a better version of {Item} cancelled while it was getting ready", itemId);
        return true;
    }

    /// <summary>Runs one pass over the pending searches. Callable by tests; serialized with the loop.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task RunPassAsync(CancellationToken ct)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        foreach (var itemId in _pending.Keys.ToArray())
        {
            if (!_pending.TryGetValue(itemId, out var row))
            {
                continue;
            }

            try
            {
                await StepAsync(row, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogWarning(e, "Preparing the search for a better version of {Item} failed; tried again later", itemId);
            }
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _worker.Recovered.WaitAsync(stoppingToken).ConfigureAwait(false);
            await EnsureLoadedAsync(stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunPassAsync(stoppingToken).ConfigureAwait(false);
                try
                {
                    await _wake.WaitAsync(_options.Tick, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _store.Changed -= Wake;
        base.Dispose();
    }

    private static List<Guid> ParseJobs(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<Guid>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void Wake()
    {
        if (_wake.CurrentCount < 4)
        {
            _wake.Release(2);
        }
    }

    private async Task StepAsync(ReleasesPendingSearch row, CancellationToken ct)
    {
        var files = _files.Resolve(row.ItemId);
        if (files is null || files.Count == 0)
        {
            await DropAsync(row, "the item has no file any more", ct).ConfigureAwait(false);
            return;
        }

        var archived = files.Where(f => f.Archived).ToList();
        if (archived.Count > 0)
        {
            await StepRestoringAsync(row, archived, ct).ConfigureAwait(false);
            return;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        if (row.Phase != ReleasesPendingSearch.PhaseWaitingForArr)
        {
            row.Phase = ReleasesPendingSearch.PhaseWaitingForArr;
            row.WaitingSince = now;
            row.UpdatedAt = now;
            await SaveAsync(row, ct).ConfigureAwait(false);
        }

        var state = _waiting.GetOrAdd(row.ItemId, (0, now, DateTime.MinValue, false));
        if (now < state.Next)
        {
            return;
        }

        var paths = files.Select(f => f.StsPath).Distinct(StringComparer.Ordinal).Take(ReleasesService.MaxFiles).ToArray();
        IReadOnlyList<ReleasesItem> live;
        try
        {
            live = await _client.LookupAsync(paths, ct).ConfigureAwait(false);
        }
        catch (ReleasesException e) when (e.Failure != ReleasesFailure.NotConfigured)
        {
            _logger.LogInformation("arr-releases cannot be asked yet for {Item}: {Reason}", row.ItemId, e.Message);
            live = [];
        }

        var ready = ReleasesCoverage.Covered(files, live, _paths).All(c => c);
        var timedOut = now - (row.WaitingSince ?? now) >= _options.ArrTimeout;
        if (ready || (timedOut && live.Count > 0))
        {
            if (!_pending.ContainsKey(row.ItemId))
            {
                return; // cancelled meanwhile
            }

            try
            {
                var tickets = await _client.StartWalksAsync(paths, ct).ConfigureAwait(false);
                _logger.LogInformation("Search for a better version of {Item} started: {Walks} walk(s){Late}", row.ItemId, tickets.Count, ready ? string.Empty : " (not every file known by arr-releases)");
                await DropAsync(row, null, ct).ConfigureAwait(false);
                return;
            }
            catch (ReleasesException e) when (e.Failure is ReleasesFailure.NotFound or ReleasesFailure.Unreachable && !timedOut)
            {
                _logger.LogInformation("arr-releases cannot walk {Item} yet: {Reason}", row.ItemId, e.Message);
            }
        }

        if (timedOut)
        {
            await DropAsync(row, "arr-releases does not know the restored files after " + _options.ArrTimeout, ct).ConfigureAwait(false);
            return;
        }

        // the mover asked the arr to rescan when it restored a file that had an arr snapshot; a title migrated from elsewhere has none, so ask once here
        if (!state.ArrRescanned && _arr is not null && ReleasesTitleQuery.For(_library, files[0]) is { } title)
        {
            await _arr.RescanTitleAsync(title.Query, ct).ConfigureAwait(false);
            state = state with { ArrRescanned = true };
        }

        // arr-releases only rereads the arrs now and then: ask it to, not more often than the gap
        var lastRescan = state.LastReleasesRescan;
        if (now - lastRescan >= _options.ReleasesRescanGap)
        {
            await _client.RescanAsync(ct).ConfigureAwait(false);
            lastRescan = now;
        }

        var delay = TimeSpan.FromTicks(Math.Min(_options.PollMax.Ticks, _options.PollInitial.Ticks << Math.Min(state.Attempt, 20)));
        _waiting[row.ItemId] = (state.Attempt + 1, now + delay, lastRescan, state.ArrRescanned);
    }

    private async Task StepRestoringAsync(ReleasesPendingSearch row, List<ReleasesFile> archived, CancellationToken ct)
    {
        if (row.Phase != ReleasesPendingSearch.PhaseRestoring)
        {
            row.Phase = ReleasesPendingSearch.PhaseRestoring;
            row.WaitingSince = null;
            row.UpdatedAt = _time.GetUtcNow().UtcDateTime;
            await SaveAsync(row, ct).ConfigureAwait(false);
            _waiting.TryRemove(row.ItemId, out _);
        }

        // a file on the archive disk with no restore job (the job failed for good, or an admin cancelled it): queue it again, a few times
        var active = (await _store.ActiveAsync(ct).ConfigureAwait(false)).Where(j => j.Kind == ArchiveJob.KindRestore).Select(j => j.FileId).ToHashSet();
        var orphans = archived.Where(f => _inventory.GetByItem(f.ItemId) is { Tier: StorageTier.Lts } r && !active.Contains(r.FileId)).ToList();
        if (orphans.Count == 0)
        {
            return;
        }

        if (row.Requeues >= _options.MaxRequeues)
        {
            await DropAsync(row, "the restore of " + orphans.Count + " file(s) did not complete", ct).ConfigureAwait(false);
            return;
        }

        var jobs = await QueueRestoresAsync(orphans, row.UserId, ct).ConfigureAwait(false);
        row.Requeues++;
        row.JobIds = JsonSerializer.Serialize(ParseJobs(row.JobIds).Concat(jobs).Distinct().ToList());
        row.UpdatedAt = _time.GetUtcNow().UtcDateTime;
        await SaveAsync(row, ct).ConfigureAwait(false);
    }

    private async Task<List<Guid>> QueueRestoresAsync(IReadOnlyList<ReleasesFile> archived, Guid? userId, CancellationToken ct)
    {
        var planned = archived.Select(f => _library.GetItemById(f.ItemId)).OfType<MediaBrowser.Controller.Entities.BaseItem>()
            .Select(i => _planner.FileOf(i)).OfType<PlannedFile>().ToList();
        var outcomes = await _planner.EnqueueFilesAsync(planned, ArchiveJob.KindRestore, ArchiveJob.OriginManual, userId, null, null, ct).ConfigureAwait(false);

        // only the jobs this search created are its own; a merged one belongs to whoever asked first
        return outcomes.Where(o => o.Outcome == "queued" && o.Job is not null).Select(o => o.Job!.Id).ToList();
    }

    private async Task DropAsync(ReleasesPendingSearch row, string? reason, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_pending.TryRemove(row.ItemId, out _))
            {
                return;
            }

            _waiting.TryRemove(row.ItemId, out _);
            await DeleteAsync(row.ItemId, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (reason is not null)
        {
            _logger.LogWarning("Search for a better version of {Item} dropped: {Reason}", row.ItemId, reason);
        }
    }

    // ---- storage

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (_loaded)
        {
            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loaded)
            {
                return;
            }

            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                foreach (var row in await context.ReleasesPendingSearches.AsNoTracking().ToListAsync(ct).ConfigureAwait(false))
                {
                    _pending[row.ItemId] = row;
                }
            }

            _loaded = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveAsync(ReleasesPendingSearch row, CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            if (await context.ReleasesPendingSearches.AnyAsync(p => p.ItemId == row.ItemId, ct).ConfigureAwait(false))
            {
                context.ReleasesPendingSearches.Update(row);
            }
            else
            {
                context.ReleasesPendingSearches.Add(row);
            }

            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task DeleteAsync(Guid itemId, CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            await context.ReleasesPendingSearches.Where(p => p.ItemId == itemId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }
    }
}
