using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyboost.Prune;

/// <summary>Reads and writes the "Keep forever" flags in <c>jellyboost.db</c>. A small table: filtering happens in memory.</summary>
public sealed class PruneKeepForeverStore
{
    private readonly JellyboostDatabase _database;

    /// <summary>Initializes a new instance of the <see cref="PruneKeepForeverStore"/> class.</summary>
    /// <param name="database">The Jellyboost database.</param>
    public PruneKeepForeverStore(JellyboostDatabase database)
    {
        _database = database;
    }

    /// <summary>Gets every row, newest change first: the titles kept now and, with <c>RemovedAt</c>, the ones released (the audit trail).</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The rows.</returns>
    public async Task<IReadOnlyList<PruneKeepForever>> AllAsync(CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var all = await context.PruneKeepForever.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
            return all.OrderByDescending(k => k.RemovedAt ?? k.CreatedAt).ThenBy(k => k.Title, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>Gets the titles kept now, newest first.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The flags.</returns>
    public async Task<IReadOnlyList<PruneKeepForever>> ActiveAsync(CancellationToken ct)
        => (await AllAsync(ct).ConfigureAwait(false)).Where(k => k.RemovedAt is null).OrderByDescending(k => k.CreatedAt).ThenBy(k => k.Title, StringComparer.Ordinal).ToArray();

    /// <summary>Gets the flag of a title, when it is kept now.</summary>
    /// <param name="itemId">The movie, series or season.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The flag, or null.</returns>
    public async Task<PruneKeepForever?> GetAsync(Guid itemId, CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            return await context.PruneKeepForever.AsNoTracking().FirstOrDefaultAsync(k => k.ItemId == itemId && k.RemovedAt == null, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Sets a flag; a title released earlier is kept again (the first one wins when it is kept already).</summary>
    /// <param name="keep">The flag.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True when the title was not kept before.</returns>
    public async Task<bool> AddAsync(PruneKeepForever keep, CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var row = await context.PruneKeepForever.FirstOrDefaultAsync(k => k.ItemId == keep.ItemId, ct).ConfigureAwait(false);
            if (row is null)
            {
                context.PruneKeepForever.Add(keep);
            }
            else if (row.RemovedAt is null)
            {
                return false;
            }
            else
            {
                row.Kind = keep.Kind;
                row.Title = keep.Title;
                row.UserId = keep.UserId;
                row.UserName = keep.UserName;
                row.CreatedAt = keep.CreatedAt;
                row.RemovedAt = null;
                row.RemovedBy = null;
                row.RemovedByName = null;
            }

            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
    }

    /// <summary>Releases a title; the row stays as the audit trail.</summary>
    /// <param name="itemId">The movie, series or season.</param>
    /// <param name="userId">Who releases it.</param>
    /// <param name="userName">That user's name.</param>
    /// <param name="now">When (UTC).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The row as saved, or null when the title was not kept.</returns>
    public async Task<PruneKeepForever?> RemoveAsync(Guid itemId, Guid? userId, string? userName, DateTime now, CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var row = await context.PruneKeepForever.FirstOrDefaultAsync(k => k.ItemId == itemId && k.RemovedAt == null, ct).ConfigureAwait(false);
            if (row is null)
            {
                return null;
            }

            row.RemovedAt = now;
            row.RemovedBy = userId;
            row.RemovedByName = userName;
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            return row;
        }
    }
}
