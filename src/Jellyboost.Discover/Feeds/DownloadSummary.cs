using Jellyboost.Discover.Arr;

namespace Jellyboost.Discover.Feeds;

/// <summary>Turns the Radarr/Sonarr queue entries of one title into a <see cref="DownloadInfo"/>.</summary>
public static class DownloadSummary
{
    // the most telling status wins for the summary: something actively downloading beats a paused one
    private static readonly string[] StatusOrder = { "downloading", "warning", "failed", "queued", "delay", "paused", "completed" };

    private static int Rank(string status)
    {
        var i = Array.IndexOf(StatusOrder, status);
        return i < 0 ? StatusOrder.Length : i;
    }

    private static double Progress(long size, long left)
        => size > 0 ? Math.Clamp(1 - ((double)left / size), 0, 1) : 0;

    /// <summary>The queue status, or "warning" when the download client is stuck on it.</summary>
    internal static string StatusOf(ArrQueueItem q)
    {
        var status = string.IsNullOrEmpty(q.Status) ? "queued" : q.Status!.ToLowerInvariant();
        var tracked = q.TrackedDownloadStatus?.ToLowerInvariant();
        return status != "failed" && tracked is "warning" or "error" ? "warning" : status;
    }

    /// <summary>null when nothing is in the queue.</summary>
    public static JellyboostDiscoverDownloadInfo? From(IReadOnlyCollection<ArrQueueItem>? raw)
    {
        if (raw is null || raw.Count == 0)
        {
            return null;
        }

        // a season pack is listed once per episode, with the same download id and sizes
        var entries = raw
            .GroupBy(d => d.DownloadId ?? d.Title ?? string.Empty)
            .Select(g =>
            {
                var first = g.First();
                var status = StatusOf(first);
                var size = Math.Max(0, (long)first.Size);
                var left = Math.Clamp((long)first.SizeLeft, 0, size);
                return new JellyboostDiscoverDownloadEntry
                {
                    Title = first.Title,
                    Status = status,
                    Size = size,
                    SizeLeft = left,
                    Progress = Progress(size, left),
                    Eta = status == "downloading" ? first.EstimatedCompletionTime : null,
                    Seasons = g.Where(d => d.Episode is not null).Select(d => d.Episode!.SeasonNumber).Distinct().Order().ToList(),
                    Episodes = g.Where(d => d.Episode is not null).Select(d => (d.Episode!.SeasonNumber, d.Episode.EpisodeNumber)).Distinct().Count(),
                };
            })
            .OrderBy(e => e.Seasons.Count > 0 ? e.Seasons[0] : 0)
            .ThenBy(e => e.Title, StringComparer.Ordinal)
            .ToList();

        var total = entries.Sum(e => e.Size);
        var totalLeft = entries.Sum(e => e.SizeLeft);
        return new JellyboostDiscoverDownloadInfo
        {
            Status = entries.MinBy(e => Rank(e.Status))!.Status,
            Size = total,
            SizeLeft = totalLeft,
            Progress = Progress(total, totalLeft),
            // the title is complete when its last download is
            Eta = entries.Select(e => e.Eta).Max(),
            Seasons = entries.SelectMany(e => e.Seasons).Distinct().Order().ToList(),
            Episodes = entries.Sum(e => e.Episodes),
            Entries = entries,
        };
    }
}
