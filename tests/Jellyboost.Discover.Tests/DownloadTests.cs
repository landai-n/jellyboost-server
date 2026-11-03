using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Arr;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class DownloadTests
{
    private static ArrQueueItem Ep(string id, int season, int episode, string status, long size, long left, DateTime? eta = null) => new()
    {
        DownloadId = id,
        Title = "pack " + id,
        Status = status,
        Size = size,
        SizeLeft = left,
        EstimatedCompletionTime = eta,
        Episode = new ArrEpisode { SeasonNumber = season, EpisodeNumber = episode },
    };

    [Fact]
    public void NothingQueued()
    {
        Assert.Null(DownloadSummary.From(null));
        Assert.Null(DownloadSummary.From(new List<ArrQueueItem>()));
    }

    [Fact]
    public void Movie()
    {
        var eta = new DateTime(2026, 11, 2, 13, 4, 12, DateTimeKind.Utc);
        var d = DownloadSummary.From(new List<ArrQueueItem>
        {
            new() { DownloadId = "A", Title = "Animals.mkv", Status = "downloading", Size = 1000, SizeLeft = 250, EstimatedCompletionTime = eta },
        })!;

        Assert.Equal("downloading", d.Status);
        Assert.Equal(0.75, d.Progress, 3);
        Assert.Equal(eta, d.Eta);
        Assert.Equal(0, d.Episodes);
        Assert.Single(d.Entries);
    }

    [Fact]
    public void SeasonPacksAreCountedOnceAndSummed()
    {
        var soon = new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc);
        var later = soon.AddHours(2);
        var d = DownloadSummary.From(new List<ArrQueueItem>
        {
                // S2 pack, paused: its stale ETA must be ignored
                Ep("B", 2, 1, "paused", 3000, 3000, soon.AddDays(-1)),
                Ep("B", 2, 2, "paused", 3000, 3000, soon.AddDays(-1)),
                // S1 pack, downloading
                Ep("A", 1, 1, "downloading", 1000, 500, soon),
                Ep("A", 1, 2, "downloading", 1000, 500, soon),
                Ep("A", 1, 3, "downloading", 1000, 500, soon),
                Ep("C", 1, 1, "Downloading", 1000, 0, later),
        })!;

        Assert.Equal(3, d.Entries.Count);
        Assert.Equal(new[] { 1, 1, 2 }, d.Entries.Select(e => e.Seasons.Single()));
        Assert.Equal(new[] { 3, 1, 2 }, d.Entries.Select(e => e.Episodes)); // A (S1), C (S1), B (S2)
        Assert.Equal("downloading", d.Status);
        Assert.Equal(5000, d.Size);
        Assert.Equal(3500, d.SizeLeft);
        Assert.Equal(0.3, d.Progress, 3);
        Assert.Equal(later, d.Eta);
        Assert.Equal(new[] { 1, 2 }, d.Seasons);
        Assert.Null(d.Entries.Single(e => e.Status == "paused").Eta);
    }

    [Fact]
    public void StuckDownloadsAreWarnings()
    {
        Assert.Equal("warning", DownloadSummary.StatusOf(new ArrQueueItem { Status = "downloading", TrackedDownloadStatus = "warning" }));
        Assert.Equal("failed", DownloadSummary.StatusOf(new ArrQueueItem { Status = "failed", TrackedDownloadStatus = "error" }));
        Assert.Equal("queued", DownloadSummary.StatusOf(new ArrQueueItem { TrackedDownloadStatus = "ok" }));
    }

    [Fact]
    public void OverlayAttachesDownloads()
    {
        var arr = new Dictionary<string, ArrMedia>
        {
            ["movie:1"] = new() { Monitored = true, Queue = new() { new() { DownloadId = "x", Status = "queued", Size = 10, SizeLeft = 10 } } },
            ["movie:2"] = new() { Monitored = true },
        };
        var input = new[]
        {
            new JellyboostDiscoverItem { MediaType = "movie", TmdbId = 1, Download = null },
            new JellyboostDiscoverItem { MediaType = "movie", TmdbId = 2, Download = new JellyboostDiscoverDownloadInfo() }, // stale, from a cached list
        };
        var r = StatusOverlay.Apply(input, arr, new Dictionary<string, string>());

        Assert.Equal("queued", r[0].Download!.Status);
        Assert.Equal(0, r[0].Download!.Progress);
        Assert.Null(r[1].Download);
    }
}
