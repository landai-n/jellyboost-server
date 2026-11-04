using System;
using System.Collections.Generic;

namespace Jellyboost.Abstractions;

/// <summary>One library item somebody still wants to watch.</summary>
/// <param name="ItemId">The library item: a movie, a season, or a series (all its seasons).</param>
/// <param name="Reason">A short code for the preview, e.g. <c>request</c>.</param>
/// <param name="Detail">Optional detail for the preview (who requested it).</param>
public sealed record ArchiveWatchlistEntry(Guid ItemId, string Reason, string? Detail = null);

/// <summary>
/// A feature that knows titles users still want to watch (a Discover request, say) and that the automatic archiving policy
/// must leave on STS. Optional: the archive works without any implementation. Implementations must answer from the database
/// and memory, never from the disk.
/// </summary>
public interface IArchiveWatchlistSource
{
    /// <summary>Gets the library items that are on somebody's watchlist right now.</summary>
    /// <returns>The items, with why.</returns>
    IReadOnlyList<ArchiveWatchlistEntry> GetWatchlist();
}
