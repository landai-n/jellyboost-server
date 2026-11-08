using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Grab;
using Jellyboost.Grab;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class DownloadTests
{
    private static GrabQueueItem Pack(int id, int season, int[] episodes, string state, long size, long left, double? eta = null) => new()
    {
        Download = new GrabDownload { Id = id, Title = "pack " + id, State = state, Size = size, SizeLeft = left, Eta = eta },
        Episodes = episodes.Select(e => (season, e)).ToList(),
    };

    [Fact]
    public void NothingDownloading()
    {
        Assert.Null(DownloadSummary.From(null));
        Assert.Null(DownloadSummary.From(new List<GrabQueueItem>()));
    }

    [Fact]
    public void ReleaseNamesHaveNoHtmlEntities()
    {
        var d = DownloadSummary.From(new List<GrabQueueItem>
        {
            new() { Download = new GrabDownload { Id = 1, Title = "90 Day Fianc&eacute; 2014 S06 &amp; more", State = "downloading", Size = 10, SizeLeft = 5 } },
        })!;

        Assert.Equal("90 Day Fiancé 2014 S06 & more", d.Entries[0].Title);
    }

    [Fact]
    public void Movie()
    {
        var d = DownloadSummary.From(new List<GrabQueueItem>
        {
            new() { Download = new GrabDownload { Id = 1, Title = "Animals.mkv", State = "downloading", Size = 1000, SizeLeft = 250, Eta = 600 } },
        })!;

        Assert.Equal("downloading", d.Status);
        Assert.Equal(0.75, d.Progress, 3);
        Assert.InRange(d.Eta!.Value, DateTime.UtcNow.AddSeconds(590), DateTime.UtcNow.AddSeconds(610));
        Assert.Equal(0, d.Episodes);
        Assert.Single(d.Entries);
    }

    [Fact]
    public void SeasonPacksAreOneEntryAndSummed()
    {
        var d = DownloadSummary.From(new List<GrabQueueItem>
        {
            // S2 pack, queued: a stale ETA must be ignored
            Pack(2, 2, [1, 2], "queued", 3000, 3000, 86_400),
            // S1 pack, downloading
            Pack(1, 1, [1, 2, 3], "downloading", 3000, 1500, 3600),
            // a single S1 episode that is done, waiting to be imported
            Pack(3, 1, [4], "completed", 1000, 0, 7200),
        })!;

        Assert.Equal(3, d.Entries.Count);
        Assert.Equal(new[] { 1, 1, 2 }, d.Entries.Select(e => e.Seasons.Single()));
        Assert.Equal(new[] { 3, 1, 2 }, d.Entries.Select(e => e.Episodes)); // pack 1 (S1), pack 3 (S1), pack 2 (S2)
        Assert.Equal("downloading", d.Status);
        Assert.Equal(7000, d.Size);
        Assert.Equal(4500, d.SizeLeft);
        Assert.Equal(1 - (4500d / 7000), d.Progress, 3);
        Assert.Equal(new[] { 1, 2 }, d.Seasons);
        Assert.Equal(6, d.Episodes);
        Assert.Null(d.Entries.Single(e => e.Status == "queued").Eta);
        Assert.Null(d.Entries.Single(e => e.Status == "completed").Eta); // only a download that is going has an end
    }

    [Theory]
    [InlineData("queued", "queued")]
    [InlineData("downloading", "downloading")]
    [InlineData("completed", "completed")]
    [InlineData("importing", "completed")]
    [InlineData("failed", "failed")]
    [InlineData("rejected", "failed")]
    [InlineData("", "queued")]
    public void TheStatusOfADownloadIsOneTheUiKnows(string state, string expected)
        => Assert.Equal(expected, DownloadSummary.StatusOf(new GrabQueueItem { Download = new GrabDownload { State = state } }));

    [Fact]
    public void WithoutSizesTheProgressIsThePercentage()
    {
        var d = DownloadSummary.From(new List<GrabQueueItem> { new() { Download = new GrabDownload { Id = 1, State = "downloading", Progress = 40 } } })!;

        Assert.Equal(0.4, d.Progress, 3);
        Assert.Equal(0, d.Size);
    }

    [Fact]
    public void OverlayAttachesDownloads()
    {
        var grab = new Dictionary<string, GrabMedia>
        {
            ["movie:1"] = new() { Wanted = true, Queue = new() { new() { Download = new GrabDownload { Id = 1, State = "queued", Size = 10, SizeLeft = 10 } } } },
            ["movie:2"] = new() { Wanted = true },
        };
        var input = new[]
        {
            new JellyboostDiscoverItem { MediaType = "movie", TmdbId = 1, Download = null },
            new JellyboostDiscoverItem { MediaType = "movie", TmdbId = 2, Download = new JellyboostDiscoverDownloadInfo() }, // stale, from a cached list
        };
        var r = StatusOverlay.Apply(input, grab, new Dictionary<string, string>());

        Assert.Equal("queued", r[0].Download!.Status);
        Assert.Equal(0, r[0].Download!.Progress);
        Assert.Null(r[1].Download);
    }
}
