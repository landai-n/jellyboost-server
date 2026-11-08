using System.Collections.Concurrent;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyboost.Languages.Playback;

/// <summary>
/// The line counts of embedded text subtitles (<c>SubtitleLineCounts</c>), kept in memory: read on every playback start. One
/// row per counted subtitle, only for videos with several text subtitles in one language.
/// </summary>
public sealed class SubtitleLines
{
    private static readonly IReadOnlyDictionary<int, int> None = new Dictionary<int, int>();

    private readonly JellyboostDatabase _database;
    private readonly Lock _lock = new();
    private ConcurrentDictionary<Guid, (DateTime FileModified, IReadOnlyDictionary<int, int> Lines)>? _items;

    /// <summary>Initializes a new instance of the <see cref="SubtitleLines"/> class.</summary>
    /// <param name="database">The Jellyboost database.</param>
    public SubtitleLines(JellyboostDatabase database)
    {
        _database = database;
    }

    /// <summary>Gets the line count per subtitle stream index of a video.</summary>
    /// <param name="itemId">The video.</param>
    /// <returns>The counts; empty when none were counted.</returns>
    public IReadOnlyDictionary<int, int> Get(Guid itemId) => Load().TryGetValue(itemId, out var entry) ? entry.Lines : None;

    /// <summary>Whether a video was counted at this file date.</summary>
    /// <param name="itemId">The video.</param>
    /// <param name="fileModified">The file's modification date.</param>
    /// <returns>True when its counts are current.</returns>
    public bool IsCurrent(Guid itemId, DateTime fileModified)
        => Load().TryGetValue(itemId, out var entry) && entry.FileModified == fileModified;

    /// <summary>Replaces the counts of a video.</summary>
    /// <param name="itemId">The video.</param>
    /// <param name="fileModified">The file's modification date.</param>
    /// <param name="lines">The line count per subtitle stream index.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task SetAsync(Guid itemId, DateTime fileModified, IReadOnlyDictionary<int, int> lines, CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            await context.SubtitleLineCounts.Where(r => r.ItemId == itemId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            var now = DateTime.UtcNow;
            context.SubtitleLineCounts.AddRange(lines.Select(l => new SubtitleLineCount
            {
                ItemId = itemId,
                StreamIndex = l.Key,
                Lines = l.Value,
                FileModified = fileModified,
                CountedAt = now,
            }));
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        Load()[itemId] = (fileModified, new Dictionary<int, int>(lines));
    }

    private ConcurrentDictionary<Guid, (DateTime FileModified, IReadOnlyDictionary<int, int> Lines)> Load()
    {
        if (_items is { } items)
        {
            return items;
        }

        lock (_lock)
        {
            if (_items is not null)
            {
                return _items;
            }

            using var context = _database.CreateContext();
            var rows = context.SubtitleLineCounts.AsNoTracking().ToList();
            _items = new ConcurrentDictionary<Guid, (DateTime, IReadOnlyDictionary<int, int>)>(rows
                .GroupBy(r => r.ItemId)
                .ToDictionary(
                    g => g.Key,
                    g => (g.Max(r => r.FileModified), (IReadOnlyDictionary<int, int>)g.ToDictionary(r => r.StreamIndex, r => r.Lines))));
            return _items;
        }
    }
}
