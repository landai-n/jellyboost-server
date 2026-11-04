using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyboost.Prune;

/// <summary>Reads and writes the notices in <c>jellyboost.db</c>. Small tables: filtering and ordering happen in memory.</summary>
public sealed class PruneNoticeStore
{
    private readonly JellyboostDatabase _database;

    /// <summary>Initializes a new instance of the <see cref="PruneNoticeStore"/> class.</summary>
    /// <param name="database">The Jellyboost database.</param>
    public PruneNoticeStore(JellyboostDatabase database)
    {
        _database = database;
    }

    /// <summary>Gets every notice, newest first.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The notices.</returns>
    public async Task<IReadOnlyList<PruneNotice>> AllAsync(CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var all = await context.PruneNotices.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
            return all.OrderByDescending(n => n.ResolvedAt ?? n.AnnouncedAt).ThenByDescending(n => n.AnnouncedAt).ToArray();
        }
    }

    /// <summary>Gets the pending notices, soonest first.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The notices.</returns>
    public async Task<IReadOnlyList<PruneNotice>> PendingAsync(CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var pending = await context.PruneNotices.AsNoTracking().Where(n => n.State == PruneNotice.Pending).ToListAsync(ct).ConfigureAwait(false);
            return pending.OrderBy(n => n.PruneAt).ThenBy(n => n.Title, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>Gets a notice.</summary>
    /// <param name="id">The notice id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The notice, or null.</returns>
    public async Task<PruneNotice?> GetAsync(Guid id, CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            return await context.PruneNotices.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Adds notices.</summary>
    /// <param name="notices">The notices.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task AddAsync(IEnumerable<PruneNotice> notices, CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            context.PruneNotices.AddRange(notices);
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Changes a notice.</summary>
    /// <param name="id">The notice id.</param>
    /// <param name="mutate">The change.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The notice as saved, or null when it does not exist.</returns>
    public async Task<PruneNotice?> UpdateAsync(Guid id, Action<PruneNotice> mutate, CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var notice = await context.PruneNotices.FirstOrDefaultAsync(n => n.Id == id, ct).ConfigureAwait(false);
            if (notice is null)
            {
                return null;
            }

            mutate(notice);
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            return notice;
        }
    }
}
