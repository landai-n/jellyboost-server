using System.Collections.Concurrent;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyboost.Archive;

/// <summary>Parameters of a job to queue.</summary>
/// <param name="Kind">archive or restore.</param>
/// <param name="FileId">The file.</param>
/// <param name="ItemId">The library item of the file.</param>
/// <param name="Title">Display title.</param>
/// <param name="Origin">manual, policy, favorite, prefetch or playback.</param>
public sealed record NewArchiveJob(string Kind, Guid FileId, Guid ItemId, string Title, string Origin)
{
    /// <summary>Gets the request this belongs to.</summary>
    public Guid RequestId { get; init; } = Guid.NewGuid();

    /// <summary>Gets the group (season or movie).</summary>
    public Guid? GroupId { get; init; }

    /// <summary>Gets the play order.</summary>
    public int SortOrder { get; init; }

    /// <summary>Gets the requesting user.</summary>
    public Guid? UserId { get; init; }

    /// <summary>Gets the conflict resolution chosen by an admin.</summary>
    public string? Resolution { get; init; }

    /// <summary>Gets a value indicating whether the job starts paused (the file is being streamed).</summary>
    public bool StartPaused { get; init; }

    /// <summary>Gets the size if known.</summary>
    public long Bytes { get; init; }

    /// <summary>Gets the priority; defaults to the origin's.</summary>
    public int? Priority { get; init; }
}

/// <summary>What <see cref="ArchiveJobStore.EnqueueAsync"/> did.</summary>
public enum EnqueueKind
{
    /// <summary>A new job was queued.</summary>
    Created,

    /// <summary>The file already had a job of that kind; it was kept (priority raised if higher).</summary>
    Merged,
}

/// <summary>The result of queuing a job.</summary>
/// <param name="Job">The job now responsible for the file.</param>
/// <param name="Kind">Created or merged.</param>
/// <param name="Replaced">An active job of the opposite kind that was cancelled in favour of this one.</param>
public sealed record EnqueueResult(ArchiveJob Job, EnqueueKind Kind, ArchiveJob? Replaced);

/// <summary>The mover's verdict on a queued job when it looks for work.</summary>
public enum JobEligibility
{
    /// <summary>Run it now.</summary>
    Run,

    /// <summary>Not now (a reader holds the file, the file is in another state); keep it queued.</summary>
    Wait,

    /// <summary>Nothing to do (already in the wanted tier); mark it done.</summary>
    Noop,
}

/// <summary>
/// The persistent job queue in <c>jellyboost.db</c>. All writes are serialized; the mover takes the next job by priority
/// (favorite &gt; prefetch &gt; manual &gt; policy), then play order, then age.
/// </summary>
public sealed class ArchiveJobStore : IDisposable
{
    private readonly JellyboostDatabase _database;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveJobStore"/> class.
    /// </summary>
    /// <param name="database">The Jellyboost database.</param>
    public ArchiveJobStore(JellyboostDatabase database)
    {
        _database = database;
    }

    /// <inheritdoc />
    public void Dispose() => _lock.Dispose();

    /// <summary>Raised when the queue changed in a way that may let the mover run something.</summary>
    public event Action? Changed;

    /// <summary>Registers the cancellation source of a running job, so cancelling the job interrupts it.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="cts">Its source.</param>
    public void RegisterRunning(Guid jobId, CancellationTokenSource cts) => _running[jobId] = cts;

    /// <summary>Forgets a running job.</summary>
    /// <param name="jobId">The job.</param>
    public void UnregisterRunning(Guid jobId) => _running.TryRemove(jobId, out _);

    /// <summary>Queues a job, merging it into the active job of the same file when there is one.</summary>
    /// <param name="request">The job.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What happened.</returns>
    public async Task<EnqueueResult> EnqueueAsync(NewArchiveJob request, CancellationToken cancellationToken = default)
    {
        EnqueueResult result;
        ArchiveJob? replaced = null;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                var priority = request.Priority ?? ArchiveJob.PriorityOf(request.Origin);
                var active = await context.ArchiveJobs.Where(j => j.FileId == request.FileId && (j.State == ArchiveJob.Queued || j.State == ArchiveJob.Running || j.State == ArchiveJob.Paused)).ToListAsync(cancellationToken).ConfigureAwait(false);
                var same = active.FirstOrDefault(j => j.Kind == request.Kind);
                if (same is not null)
                {
                    if (priority > same.Priority)
                    {
                        same.Priority = priority;
                        same.Origin = request.Origin;
                        if (same.State == ArchiveJob.Paused && request.Origin != ArchiveJob.OriginPrefetch)
                        {
                            same.State = ArchiveJob.Queued;
                        }
                    }

                    same.SortOrder = Math.Min(same.SortOrder, request.SortOrder);
                    if (request.Resolution is not null)
                    {
                        same.Resolution = request.Resolution;
                        if (same.State == ArchiveJob.Failed)
                        {
                            same.State = ArchiveJob.Queued;
                        }
                    }

                    same.UpdatedAt = DateTime.UtcNow;
                    await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    result = new EnqueueResult(same.Clone(), EnqueueKind.Merged, null);
                }
                else
                {
                    foreach (var other in active)
                    {
                        other.State = ArchiveJob.Cancelled;
                        other.FinishedAt = DateTime.UtcNow;
                        other.UpdatedAt = DateTime.UtcNow;
                        other.LastError = "Superseded by a " + request.Kind + " request";
                        replaced = other.Clone();
                        InterruptRunning(other.Id);
                    }

                    var now = DateTime.UtcNow;
                    var job = new ArchiveJob
                    {
                        Id = Guid.NewGuid(),
                        RequestId = request.RequestId,
                        Kind = request.Kind,
                        FileId = request.FileId,
                        ItemId = request.ItemId,
                        Title = request.Title,
                        GroupId = request.GroupId,
                        SortOrder = request.SortOrder,
                        Origin = request.Origin,
                        Priority = priority,
                        State = request.StartPaused ? ArchiveJob.Paused : ArchiveJob.Queued,
                        BytesTotal = request.Bytes,
                        Resolution = request.Resolution,
                        UserId = request.UserId,
                        CreatedAt = now,
                        UpdatedAt = now,
                    };
                    context.ArchiveJobs.Add(job);
                    await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    result = new EnqueueResult(job.Clone(), EnqueueKind.Created, replaced);
                }
            }
        }
        finally
        {
            _lock.Release();
        }

        Changed?.Invoke();
        return result;
    }

    /// <summary>Gets a job.</summary>
    /// <param name="id">The id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The job or null.</returns>
    public async Task<ArchiveJob?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            return await context.ArchiveJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Lists jobs, newest first.</summary>
    /// <param name="state">Optional state filter.</param>
    /// <param name="skip">Rows to skip.</param>
    /// <param name="take">Rows to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The page and the total count.</returns>
    public async Task<(IReadOnlyList<ArchiveJob> Jobs, int Total)> ListAsync(string? state, int skip, int take, CancellationToken cancellationToken = default)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var query = context.ArchiveJobs.AsNoTracking().AsQueryable();
            if (!string.IsNullOrEmpty(state))
            {
                query = query.Where(j => j.State == state);
            }

            var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
            var all = await query.ToListAsync(cancellationToken).ConfigureAwait(false); // SQLite cannot order by DateTime in SQL here
            return (all.OrderByDescending(j => j.CreatedAt).Skip(skip).Take(take).ToArray(), total);
        }
    }

    /// <summary>Counts the jobs per state.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>State to count.</returns>
    public async Task<Dictionary<string, int>> CountByStateAsync(CancellationToken cancellationToken = default)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var groups = await context.ArchiveJobs.AsNoTracking().GroupBy(j => j.State).Select(g => new { g.Key, N = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false);
            return groups.ToDictionary(g => g.Key, g => g.N);
        }
    }

    /// <summary>Gets the jobs that still have work to do.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Queued, running and paused jobs.</returns>
    public async Task<IReadOnlyList<ArchiveJob>> ActiveAsync(CancellationToken cancellationToken = default)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            return await context.ArchiveJobs.AsNoTracking().Where(j => j.State == ArchiveJob.Queued || j.State == ArchiveJob.Running || j.State == ArchiveJob.Paused).ToListAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Gets the active jobs of one file.</summary>
    /// <param name="fileId">The file.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The jobs.</returns>
    public async Task<IReadOnlyList<ArchiveJob>> ActiveForFileAsync(Guid fileId, CancellationToken cancellationToken = default)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            return await context.ArchiveJobs.AsNoTracking().Where(j => j.FileId == fileId && (j.State == ArchiveJob.Queued || j.State == ArchiveJob.Running || j.State == ArchiveJob.Paused)).ToListAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Takes the best runnable job and marks it running.</summary>
    /// <param name="eligibility">The mover's verdict on a job; <see cref="JobEligibility.Noop"/> marks it done.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The job, or null when there is nothing to run.</returns>
    public async Task<ArchiveJob?> ClaimNextAsync(Func<ArchiveJob, JobEligibility> eligibility, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                var now = DateTime.UtcNow;
                var queued = (await context.ArchiveJobs.Where(j => j.State == ArchiveJob.Queued).ToListAsync(cancellationToken).ConfigureAwait(false))
                    .Where(j => j.NextAttemptAt is null || j.NextAttemptAt <= now)
                    .OrderByDescending(j => j.Priority).ThenBy(j => j.SortOrder).ThenBy(j => j.CreatedAt)
                    .ToList();
                ArchiveJob? claimed = null;
                foreach (var job in queued)
                {
                    var verdict = eligibility(job);
                    if (verdict == JobEligibility.Noop)
                    {
                        job.State = ArchiveJob.Done;
                        job.FinishedAt = now;
                        job.UpdatedAt = now;
                        job.LastError = null;
                    }
                    else if (verdict == JobEligibility.Run && claimed is null)
                    {
                        job.State = ArchiveJob.Running;
                        job.StartedAt = now;
                        job.UpdatedAt = now;
                        job.BytesDone = 0;
                        job.DeferReason = null;
                        claimed = job;
                    }
                }

                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return claimed?.Clone();
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Changes a job.</summary>
    /// <param name="id">The job.</param>
    /// <param name="mutate">The change.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updated job, or null if it does not exist.</returns>
    public async Task<ArchiveJob?> UpdateAsync(Guid id, Action<ArchiveJob> mutate, CancellationToken cancellationToken = default)
    {
        ArchiveJob? result;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                var job = await context.ArchiveJobs.FirstOrDefaultAsync(j => j.Id == id, cancellationToken).ConfigureAwait(false);
                if (job is null)
                {
                    return null;
                }

                mutate(job);
                job.UpdatedAt = DateTime.UtcNow;
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                result = job.Clone();
            }
        }
        finally
        {
            _lock.Release();
        }

        Changed?.Invoke();
        return result;
    }

    /// <summary>Records the progress of a running job (no queue wake-up).</summary>
    /// <param name="id">The job.</param>
    /// <param name="done">Bytes copied.</param>
    /// <param name="total">Bytes to copy.</param>
    /// <returns>A task.</returns>
    public async Task SetProgressAsync(Guid id, long done, long total)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                await context.ArchiveJobs.Where(j => j.Id == id && j.State == ArchiveJob.Running)
                    .ExecuteUpdateAsync(u => u.SetProperty(j => j.BytesDone, done).SetProperty(j => j.BytesTotal, total)).ConfigureAwait(false);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Finishes a job in a final state, unless it already is in one (a cancelled job stays cancelled).</summary>
    /// <param name="id">The job.</param>
    /// <param name="state">done, failed or queued (for a retry).</param>
    /// <param name="error">The error to record.</param>
    /// <param name="nextAttempt">When it may run again.</param>
    /// <param name="conflict">Whether the failure is a conflict.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The job.</returns>
    public Task<ArchiveJob?> CompleteAsync(Guid id, string state, string? error, DateTime? nextAttempt = null, bool conflict = false, CancellationToken cancellationToken = default)
        => UpdateAsync(
            id,
            j =>
            {
                if (j.State == ArchiveJob.Cancelled)
                {
                    return;
                }

                j.State = state;
                j.LastError = error;
                j.NextAttemptAt = nextAttempt;
                j.Conflict = conflict;
                j.DeferReason = null;
                if (state is ArchiveJob.Done or ArchiveJob.Failed)
                {
                    j.FinishedAt = DateTime.UtcNow;
                }

                if (state == ArchiveJob.Done)
                {
                    j.BytesDone = j.BytesTotal;
                }
            },
            cancellationToken);

    /// <summary>Cancels a job; a running job is interrupted and cleans up after itself.</summary>
    /// <param name="id">The job.</param>
    /// <param name="reason">Why.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True when the job was active and is now cancelled.</returns>
    public async Task<bool> CancelAsync(Guid id, string reason, CancellationToken cancellationToken = default)
        => await CancelWhereAsync(j => j.Id == id, reason, cancellationToken).ConfigureAwait(false) > 0;

    /// <summary>Cancels every active job matching a predicate.</summary>
    /// <param name="predicate">Which jobs.</param>
    /// <param name="reason">Why.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of jobs cancelled.</returns>
    public async Task<int> CancelWhereAsync(Func<ArchiveJob, bool> predicate, string reason, CancellationToken cancellationToken = default)
    {
        var n = 0;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                var active = await context.ArchiveJobs.Where(j => j.State == ArchiveJob.Queued || j.State == ArchiveJob.Running || j.State == ArchiveJob.Paused).ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var job in active.Where(predicate))
                {
                    job.State = ArchiveJob.Cancelled;
                    job.LastError = reason;
                    job.FinishedAt = DateTime.UtcNow;
                    job.UpdatedAt = DateTime.UtcNow;
                    InterruptRunning(job.Id);
                    n++;
                }

                if (n > 0)
                {
                    await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _lock.Release();
        }

        if (n > 0)
        {
            Changed?.Invoke();
        }

        return n;
    }

    /// <summary>Puts the paused jobs of a file back in the queue.</summary>
    /// <param name="fileId">The file.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of jobs resumed.</returns>
    public async Task<int> ResumePausedAsync(Guid fileId, CancellationToken cancellationToken = default)
    {
        var n = 0;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                var paused = await context.ArchiveJobs.Where(j => j.FileId == fileId && j.State == ArchiveJob.Paused).ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var job in paused)
                {
                    job.State = ArchiveJob.Queued;
                    job.UpdatedAt = DateTime.UtcNow;
                    n++;
                }

                if (n > 0)
                {
                    await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _lock.Release();
        }

        if (n > 0)
        {
            Changed?.Invoke();
        }

        return n;
    }

    /// <summary>Puts jobs left running by a crash back in the queue (startup recovery).</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of jobs requeued.</returns>
    public async Task<int> RequeueRunningAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                var running = await context.ArchiveJobs.Where(j => j.State == ArchiveJob.Running).ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var job in running)
                {
                    job.State = ArchiveJob.Queued;
                    job.BytesDone = 0;
                    job.NextAttemptAt = null;
                    job.UpdatedAt = DateTime.UtcNow;
                }

                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return running.Count;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private void InterruptRunning(Guid id)
    {
        if (_running.TryGetValue(id, out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
