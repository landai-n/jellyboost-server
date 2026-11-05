using Jellyboost.Data.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>
/// The mover as a hosted service: crash recovery at startup, then two loops. The job loop runs one file move at a time,
/// highest priority first. The maintenance loop drains finished swaps, runs the deferred LTS deletes while the disk is
/// awake, retries skipped jellyboost-grab work and sweeps leaked readers; it never waits behind a long copy.
/// </summary>
public sealed class ArchiveWorker : BackgroundService
{
    private readonly ArchiveInventory _inventory;
    private readonly ArchiveJobStore _store;
    private readonly ArchiveMover _mover;
    private readonly ArchiveReconciler _reconciler;
    private readonly FileReaderRegistry _readers;
    private readonly ISessionManager _sessions;
    private readonly ArchiveOptions _options;
    private readonly ILogger<ArchiveWorker> _logger;
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly SemaphoreSlim _jobPass = new(1, 1);
    private readonly SemaphoreSlim _maintenancePass = new(1, 1);
    private readonly TaskCompletionSource _recovered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveWorker"/> class.
    /// </summary>
    /// <param name="inventory">The inventory.</param>
    /// <param name="store">The job store.</param>
    /// <param name="mover">The mover.</param>
    /// <param name="reconciler">The reconciler.</param>
    /// <param name="readers">The reader registry.</param>
    /// <param name="sessions">The session manager.</param>
    /// <param name="options">The options.</param>
    /// <param name="logger">The logger.</param>
    public ArchiveWorker(
        ArchiveInventory inventory,
        ArchiveJobStore store,
        ArchiveMover mover,
        ArchiveReconciler reconciler,
        FileReaderRegistry readers,
        ISessionManager sessions,
        ArchiveOptions options,
        ILogger<ArchiveWorker> logger)
    {
        _inventory = inventory;
        _store = store;
        _mover = mover;
        _reconciler = reconciler;
        _readers = readers;
        _sessions = sessions;
        _options = options;
        _logger = logger;
        _store.Changed += Wake;
        _readers.ReaderEnded += Wake;
    }

    /// <summary>Gets a task that completes when startup recovery is done.</summary>
    public Task Recovered => _recovered.Task;

    /// <summary>Wakes both loops.</summary>
    public void Wake()
    {
        if (_wake.CurrentCount < 4)
        {
            _wake.Release(2);
        }
    }

    /// <summary>Runs one pass of the job loop: claims the best runnable job and runs it. Callable by tests; serialized with the loop.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True when a job ran.</returns>
    public async Task<bool> RunJobPassAsync(CancellationToken cancellationToken)
    {
        await _jobPass.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var blockedPolicy = new List<ArchiveJob>();
            var job = await _store.ClaimNextAsync(
                j =>
                {
                    var verdict = _mover.Evaluate(j, out var blocked);
                    if (blocked)
                    {
                        blockedPolicy.Add(j);
                    }

                    return verdict;
                },
                cancellationToken).ConfigureAwait(false);

            foreach (var b in blockedPolicy)
            {
                // a policy archive meets a reader: user interest wins, the rest of the season or movie goes with it
                await CancelPolicyGroupAsync(b, cancellationToken).ConfigureAwait(false);
            }

            if (job is null)
            {
                return false;
            }

            await _mover.RunJobAsync(job, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _jobPass.Release();
        }
    }

    /// <summary>Runs one maintenance pass: drains, deferred deletes, stale inventory rows, jellyboost-grab retries, leak sweep. Callable by tests.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task MaintenanceAsync(CancellationToken cancellationToken)
    {
        await _maintenancePass.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _mover.DrainPendingAsync().ConfigureAwait(false);
            await _mover.RunDeferredDeletesAsync(cancellationToken).ConfigureAwait(false);
            await _reconciler.RunIfDueAsync(cancellationToken).ConfigureAwait(false); // before the jellyboost-grab retries: a dead row has nothing to re-monitor
            await _mover.ReconcileGrabAsync(cancellationToken).ConfigureAwait(false);
            SweepLeakedReaders();
        }
        finally
        {
            _maintenancePass.Release();
        }
    }

    /// <summary>Drops transcode readers older than the leak age that no session accounts for.</summary>
    /// <returns>The number of readers dropped.</returns>
    public int SweepLeakedReaders()
    {
        var sessions = _sessions.Sessions.ToList();
        var nowPlaying = sessions.Select(s => s.FullNowPlayingItem?.Path ?? string.Empty)
            .Concat(sessions.Select(s => s.NowPlayingItem?.Path ?? string.Empty))
            .Where(p => p.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var playingItems = sessions.Select(s => s.NowPlayingItem?.Id ?? Guid.Empty).Where(i => i != Guid.Empty).ToHashSet();
        var dropped = _readers.SweepLeaks(
            _options.ReaderLeakAge,
            path =>
            {
                if (nowPlaying.Contains(path))
                {
                    return true;
                }

                var row = _inventory.GetByPath(path);
                return row is not null && JsonItemIds(row).Any(playingItems.Contains);
            });
        if (dropped > 0)
        {
            _logger.LogWarning("Dropped {Count} leaked transcode reader(s)", dropped);
        }

        return dropped;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_inventory.IsEnabled)
        {
            _recovered.TrySetResult();
            return;
        }

        try
        {
            await Task.Yield();
            var recovered = await _mover.RecoverAsync(stoppingToken).ConfigureAwait(false);
            if (recovered > 0)
            {
                _logger.LogInformation("Archive recovery handled {Count} file(s) and job(s)", recovered);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Archive recovery failed");
        }
        finally
        {
            _recovered.TrySetResult();
        }

        var maintenance = Task.Run(() => LoopAsync(MaintenanceAsync, stoppingToken), stoppingToken);
        var jobs = Task.Run(() => LoopAsync(async ct => { while (await RunJobPassAsync(ct).ConfigureAwait(false)) { } }, stoppingToken), stoppingToken);
        try
        {
            await Task.WhenAll(maintenance, jobs).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _store.Changed -= Wake;
        _readers.ReaderEnded -= Wake;
        base.Dispose();
    }

    private static IEnumerable<Guid> JsonItemIds(Data.Entities.StorageTier row)
        => System.Text.Json.JsonSerializer.Deserialize<Guid[]>(row.ItemIds) ?? [];

    private async Task LoopAsync(Func<CancellationToken, Task> pass, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await pass(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Archive pass failed");
            }

            try
            {
                await _wake.WaitAsync(_options.TickInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task CancelPolicyGroupAsync(ArchiveJob blocked, CancellationToken ct)
    {
        var group = blocked.GroupId;
        var n = await _store.CancelWhereAsync(
            j => j.Origin == ArchiveJob.OriginPolicy && j.Kind == ArchiveJob.KindArchive && (j.Id == blocked.Id || (group is not null && j.GroupId == group)),
            "A user started playing it; the policy archive was cancelled",
            ct).ConfigureAwait(false);
        if (n > 0)
        {
            _logger.LogInformation("Cancelled {Count} policy archive job(s) of {Title}: the file is being read", n, blocked.Title);
        }
    }
}
