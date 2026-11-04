using System.Collections.Concurrent;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Jellyfin.Database.Implementations;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>
/// Tells a manual "mark as played" from a real play. Jellyfin stamps a mark with <c>LastPlayedDate = now</c> (Next Up needs the
/// date, so that stays), which makes a bulk-marked library look "played today" to the archive policy. This service records
/// every mark (<see cref="PlayedMark"/>) and the policy reads the real last play through <see cref="Resolve"/>.
/// <para>
/// A mark is recognised by <c>SaveReason == TogglePlayed</c>, <c>Played == true</c> and a <c>LastPlayedDate</c> within
/// <see cref="RecentWindow"/> of now: <c>BaseItem.MarkPlayed</c> keeps an existing date when the client sends none, so a mark
/// that did not move the date is no mark. Handlers only enqueue; the database writes are batched (a folder mark fans out to
/// hundreds of events) by a short debounce, and every reader calls <see cref="FlushAsync"/> first.
/// </para>
/// <para>
/// The user data event fires after the save, so the date a mark overwrote is not in the event. The service therefore mirrors
/// the last <em>real</em> play of every (user, item) in memory: built once at startup from <c>UserData</c> (seeing through the
/// marks already stored) and kept current by every user data event. A mark stores that mirrored date as
/// <c>PreviousLastPlayedDate</c>. The only gap is a <c>LastPlayedDate</c> changed behind Jellyfin's back (direct database
/// edits while the server runs) or a failed startup load; then the previous date is recorded as unknown (<c>null</c>).
/// </para>
/// </summary>
public sealed class PlayedMarkService : IHostedService, IDisposable
{
    /// <summary>How far apart two dates may be and still be "the same" (a stored date round-trips with some precision loss).</summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2);

    /// <summary>How close to now a played date must be for the save to have been a mark (clients may send their own clock).</summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    private const int Chunk = 400;

    private readonly IUserDataManager _userData;
    private readonly IDbContextFactory<JellyfinDbContext> _jellyfinDb;
    private readonly JellyboostDatabase _database;
    private readonly ArchiveInventory _inventory;
    private readonly ILogger<PlayedMarkService> _logger;
    private readonly ConcurrentQueue<Op> _queue = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly ConcurrentDictionary<(Guid, Guid), DateTime> _real = new();
    private readonly ConcurrentDictionary<(Guid, Guid), DateTime> _marked = new();
    private int _scheduled;
    private volatile bool _ready;
    private volatile bool _stopped;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlayedMarkService"/> class.
    /// </summary>
    /// <param name="userData">The user data manager.</param>
    /// <param name="jellyfinDb">The server database (user data in bulk).</param>
    /// <param name="database">The Jellyboost database.</param>
    /// <param name="inventory">The inventory (the service only runs when the archive is on).</param>
    /// <param name="logger">The logger.</param>
    public PlayedMarkService(IUserDataManager userData, IDbContextFactory<JellyfinDbContext> jellyfinDb, JellyboostDatabase database, ArchiveInventory inventory, ILogger<PlayedMarkService> logger)
    {
        _userData = userData;
        _jellyfinDb = jellyfinDb;
        _database = database;
        _inventory = inventory;
        _logger = logger;
    }

    private enum OpKind
    {
        Upsert,
        Delete,
    }

    /// <summary>
    /// The last play to count for an item: the user data date, or the date before the mark when the mark is the only thing
    /// that wrote it. A mark that no longer matches the date is stale (a later real play) and ignored.
    /// </summary>
    /// <param name="lastPlayed">The <c>LastPlayedDate</c> of the user data.</param>
    /// <param name="mark">The mark of the same user and item, if any.</param>
    /// <returns>The real last play, or <c>null</c> for never played.</returns>
    public static DateTime? Resolve(DateTime? lastPlayed, PlayedMark? mark)
        => lastPlayed is { } t && mark is not null && (t - mark.MarkedAt).Duration() <= Tolerance ? mark.PreviousLastPlayedDate : lastPlayed;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_inventory.IsEnabled)
        {
            return;
        }

        try
        {
            await LoadMirrorAsync(cancellationToken).ConfigureAwait(false);
            _ready = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Reading the played dates failed; marks will be recorded without their previous play date");
        }

        _userData.UserDataSaved += OnUserDataSaved;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _userData.UserDataSaved -= OnUserDataSaved;
        _stopped = true;
        await FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Writes the queued changes to the database.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ops = new List<Op>();
            while (_queue.TryDequeue(out var op))
            {
                ops.Add(op);
            }

            if (ops.Count > 0)
            {
                Apply(ops);
            }
        }
        finally
        {
            _flushGate.Release();
        }
    }

    /// <summary>Loads every mark, after flushing the queue.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The marks by (user, item).</returns>
    public async Task<Dictionary<(Guid UserId, Guid ItemId), PlayedMark>> LoadAsync(CancellationToken cancellationToken)
    {
        await FlushAsync(cancellationToken).ConfigureAwait(false);
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var marks = await context.PlayedMarks.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            return marks.ToDictionary(m => (m.UserId, m.ItemId));
        }
    }

    /// <inheritdoc />
    public void Dispose() => _flushGate.Dispose();

    private async Task LoadMirrorAsync(CancellationToken ct)
    {
        var marks = await LoadAsync(ct).ConfigureAwait(false);
        var db = await _jellyfinDb.CreateDbContextAsync(ct).ConfigureAwait(false);
        List<(Guid UserId, Guid ItemId, DateTime At)> rows;
        await using (db.ConfigureAwait(false))
        {
            rows = (await db.UserData.AsNoTracking()
                .Where(d => d.LastPlayedDate != null)
                .Select(d => new { d.UserId, d.ItemId, d.LastPlayedDate })
                .ToListAsync(ct).ConfigureAwait(false))
                .Select(d => (d.UserId, d.ItemId, At: UtcDateTimeConverter.ToUtc(d.LastPlayedDate!.Value)))
                .ToList();
        }

        foreach (var (userId, itemId, at) in rows)
        {
            var key = (userId, itemId);
            DateTime? real = at;
            if (marks.TryGetValue(key, out var mark) && (at - mark.MarkedAt).Duration() <= Tolerance)
            {
                real = mark.PreviousLastPlayedDate;
                _marked[key] = mark.MarkedAt;
            }

            if (real is { } r && (!_real.TryGetValue(key, out var old) || r > old))
            {
                _real[key] = r;
            }
        }
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        if (e.Item is not { } item || e.UserData is not { } data)
        {
            return;
        }

        var key = (e.UserId, item.Id);
        DateTime? at = data.LastPlayedDate is { } d ? UtcDateTimeConverter.ToUtc(d) : null;

        if (e.SaveReason == UserDataSaveReason.TogglePlayed)
        {
            if (!data.Played)
            {
                _real.TryRemove(key, out _);
                if (_marked.TryRemove(key, out _))
                {
                    Enqueue(new Op(OpKind.Delete, key.Item1, key.Item2, null, null, true));
                }

                return;
            }

            if (at is { } t && (DateTime.UtcNow - t).Duration() <= RecentWindow)
            {
                // a mark: the date is Jellyfin's "now", the real play stays in the mirror
                DateTime? previous = _real.TryGetValue(key, out var real) ? real : null;
                _marked[key] = t;
                Enqueue(new Op(OpKind.Upsert, key.Item1, key.Item2, t, previous, _ready));
                return;
            }
        }

        // anything else saved a date that is real, unless it is still the one a mark wrote
        if (at is null)
        {
            _real.TryRemove(key, out _);
        }
        else if (_marked.TryGetValue(key, out var markedAt) && (at.Value - markedAt).Duration() <= Tolerance)
        {
            return;
        }
        else
        {
            _real[key] = at.Value;
        }

        if (_marked.TryRemove(key, out _))
        {
            Enqueue(new Op(OpKind.Delete, key.Item1, key.Item2, null, null, true));
        }
    }

    private void Enqueue(Op op)
    {
        _queue.Enqueue(op);
        if (_stopped || Interlocked.CompareExchange(ref _scheduled, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(Debounce).ConfigureAwait(false);
            Interlocked.Exchange(ref _scheduled, 0);
            try
            {
                await FlushAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // shutting down
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Writing the played marks failed");
            }
        });
    }

    private void Apply(List<Op> ops)
    {
        // state per key after the ops, starting from what the database holds
        var existing = new Dictionary<(Guid, Guid), PlayedMark>();
        var context = _database.CreateContext();
        using (context)
        {
            foreach (var byUser in ops.GroupBy(o => o.UserId))
            {
                foreach (var ids in byUser.Select(o => o.ItemId).Distinct().Chunk(Chunk))
                {
                    var user = byUser.Key;
                    foreach (var m in context.PlayedMarks.Where(m => m.UserId == user && ids.Contains(m.ItemId)))
                    {
                        existing[(m.UserId, m.ItemId)] = m;
                    }
                }
            }

            var state = new Dictionary<(Guid, Guid), PlayedMark?>();
            foreach (var m in existing)
            {
                state[m.Key] = m.Value;
            }

            foreach (var op in ops)
            {
                var key = (op.UserId, op.ItemId);
                state.TryGetValue(key, out var mark);
                switch (op.Kind)
                {
                    case OpKind.Upsert:
                        if (mark is null)
                        {
                            state[key] = new PlayedMark { UserId = op.UserId, ItemId = op.ItemId, MarkedAt = op.At!.Value, PreviousLastPlayedDate = op.PreviousKnown ? op.Previous : null };
                        }
                        else
                        {
                            mark.MarkedAt = op.At!.Value;
                            if (op.PreviousKnown)
                            {
                                mark.PreviousLastPlayedDate = op.Previous;
                            }
                        }

                        break;
                    case OpKind.Delete:
                        state[key] = null;
                        break;
                    default:
                        state[key] = null;
                        break;
                }
            }

            foreach (var (key, mark) in state)
            {
                var had = existing.TryGetValue(key, out var old);
                if (mark is null)
                {
                    if (had)
                    {
                        context.PlayedMarks.Remove(old!);
                    }
                }
                else if (!had)
                {
                    context.PlayedMarks.Add(mark);
                }
            }

            context.SaveChanges();
        }
    }

    private sealed record Op(OpKind Kind, Guid UserId, Guid ItemId, DateTime? At, DateTime? Previous, bool PreviousKnown);
}
