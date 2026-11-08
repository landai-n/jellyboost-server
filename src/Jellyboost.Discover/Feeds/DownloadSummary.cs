using System.Net;
using Jellyboost.Discover.Grab;

namespace Jellyboost.Discover.Feeds;

/// <summary>Turns the active jellyboost-grab downloads of one title into a <see cref="JellyboostDiscoverDownloadInfo"/>.</summary>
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

    /// <summary>The status the UI knows for a download state: a finished download waiting to be imported is "completed".</summary>
    internal static string StatusOf(GrabQueueItem q)
        => q.Download.State?.ToLowerInvariant() switch
        {
            "downloading" => "downloading",
            "completed" or "importing" or "imported" => "completed",
            "failed" or "rejected" => "failed",
            _ => "queued",
        };

    /// <summary>null when nothing is downloading.</summary>
    public static JellyboostDiscoverDownloadInfo? From(IReadOnlyCollection<GrabQueueItem>? raw)
    {
        if (raw is null || raw.Count == 0)
        {
            return null;
        }

        // a season pack is one download that brings several episodes
        var entries = raw
            .Select(q =>
            {
                var status = StatusOf(q);
                var size = Math.Max(0, q.Download.Size ?? 0);
                var left = size == 0 ? 0 : Math.Clamp(q.Download.SizeLeft ?? (long)Math.Round(size * (1 - q.Download.Fraction)), 0, size);
                return new JellyboostDiscoverDownloadEntry
                {
                    // grab before 1.12.2 kept indexers' HTML entities in release names ("Fianc&eacute;")
                    Title = q.Download.Title is { } title ? WebUtility.HtmlDecode(title) : null,
                    Status = status,
                    Size = size,
                    SizeLeft = left,
                    Progress = size > 0 ? Progress(size, left) : q.Download.Fraction,
                    Eta = status == "downloading" && q.Download.Eta is > 0 ? DateTime.UtcNow.AddSeconds(q.Download.Eta.Value) : null,
                    Seasons = q.Episodes.Select(e => e.Season).Distinct().Order().ToList(),
                    Episodes = q.Episodes.Distinct().Count(),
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
            Progress = total > 0 ? Progress(total, totalLeft) : entries.Average(e => e.Progress),
            // the title is complete when its last download is
            Eta = entries.Select(e => e.Eta).Max(),
            Seasons = entries.SelectMany(e => e.Seasons).Distinct().Order().ToList(),
            Episodes = entries.Sum(e => e.Episodes),
            Entries = entries,
        };
    }
}
