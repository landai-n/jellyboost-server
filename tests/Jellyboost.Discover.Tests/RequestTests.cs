using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Grab;
using Jellyboost.Discover.Storage;
using Jellyboost.Grab;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class RequestTests
{
    private static readonly DateTime Now = new(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc);

    private static GrabMedia Movie(TimeSpan addedAgo, bool available = true) => new()
    {
        MediaType = "movie", Wanted = true, IsAvailable = available, Added = Now - addedAgo,
    };

    private static RequestRecord Asked(TimeSpan ago) => new() { UserName = "someone", At = Now - ago };

    [Fact]
    public void MovieStates()
    {
        Assert.Equal("searching", RequestSummary.From(Movie(TimeSpan.FromMinutes(1)), null, Now)!.State);
        // the search on add is over and nothing was grabbed
        Assert.Equal("notFound", RequestSummary.From(Movie(TimeSpan.FromMinutes(5)), null, Now)!.State);
        Assert.Equal("notFound", RequestSummary.From(Movie(TimeSpan.FromHours(3)), null, Now)!.State);
        Assert.Equal("unreleased", RequestSummary.From(Movie(TimeSpan.FromHours(3), available: false), null, Now)!.State);
        // asked again just now: searching again
        Assert.Equal("searching", RequestSummary.From(Movie(TimeSpan.FromDays(300)), Asked(TimeSpan.FromMinutes(1)), Now)!.State);
    }

    [Fact]
    public void ASearchJellyboostGrabIsRunningMeansSearching()
    {
        var m = Movie(TimeSpan.FromDays(3));
        m.Searching = true;
        Assert.Equal("searching", RequestSummary.From(m, null, Now)!.State);
    }

    [Fact]
    public void TheSearchingFlagAndTheDownloadsAreTiedToTheirTitle()
    {
        var titles = new[]
        {
            new GrabTitleSummary { Id = 1, Kind = "movie", TmdbId = 11, Wanted = true, Searching = true },
            new GrabTitleSummary { Id = 2, Kind = "movie", TmdbId = 22, Wanted = true },
            new GrabTitleSummary { Id = 5, Kind = "series", TmdbId = 55, Wanted = true, Searching = true },
            new GrabTitleSummary { Id = 6, Kind = "series", TmdbId = 66 },
            new GrabTitleSummary { Id = 7, Kind = "movie", TmdbId = 0 }, // nothing can show a title without a TMDB id
        };
        var downloads = new[]
        {
            new GrabDownload { Id = 1, TitleId = 2, State = "downloading" },
            new GrabDownload { Id = 2, TitleId = 1, State = "imported" }, // finished: not in the queue
            new GrabDownload { Id = 3, TitleId = 99, State = "downloading" },
        };

        var map = GrabLibrary.Build(titles, downloads);

        Assert.Equal(4, map.Count);
        Assert.True(map["movie:11"].Searching);
        Assert.Empty(map["movie:11"].Queue);
        Assert.False(map["movie:22"].Searching);
        Assert.Single(map["movie:22"].Queue);
        Assert.True(map["tv:55"].Searching);
        Assert.False(map["tv:66"].Searching);
        Assert.Equal((5, "tv"), (map["tv:55"].GrabId, map["tv:55"].MediaType));
    }

    [Fact]
    public void TheEpisodesOfADownloadAreNumberedFromTheFullTitle()
    {
        var title = new GrabTitle { Id = 5, Kind = "series", TmdbId = 55 };
        title.Episodes.Items.Add(new GrabEpisode { Id = 50, Season = 2, Episode = 1 });
        title.Episodes.Items.Add(new GrabEpisode { Id = 51, Season = 2, Episode = 2 });
        title.Seasons.Add(new GrabSeason { Season = 0, Episodes = 1 });
        title.Seasons.Add(new GrabSeason { Season = 2, Episodes = 2, Wanted = true });

        var map = GrabLibrary.Build(
            [new GrabTitleSummary { Id = 5, Kind = "series", TmdbId = 55 }],
            [new GrabDownload { Id = 1, TitleId = 5, State = "downloading", EpisodeIds = [50, 51] }],
            new Dictionary<int, GrabTitle> { [5] = title });

        var media = map["tv:55"];
        Assert.Equal([(2, 1), (2, 2)], media.Queue.Single().Episodes);
        Assert.Equal([2], media.Seasons.Select(s => s.Season)); // no specials
        Assert.Equal([2], DownloadSummary.From(media.Queue)!.Seasons);
        Assert.Equal(2, DownloadSummary.From(media.Queue)!.Episodes);
    }

    [Fact]
    public void SearchAgainSearchesTheTitleOnce_OrEachSeasonInOrder()
    {
        var tv = new GrabMedia { MediaType = "tv", GrabId = 72 };

        Assert.Equal([null], GrabLibrary.SearchSeasons(tv, null));
        Assert.Equal([null], GrabLibrary.SearchSeasons(tv, new List<int>()));
        Assert.Equal([1, 3], GrabLibrary.SearchSeasons(tv, new List<int> { 3, 1, 3 }));
        Assert.Equal([null], GrabLibrary.SearchSeasons(new GrabMedia { MediaType = "movie", GrabId = 5 }, new List<int> { 1 }));
    }

    [Fact]
    public void SearchingAgainReArmsTheWindowButKeepsTheRequest()
    {
        var asked = Asked(TimeSpan.FromDays(2));
        Assert.Equal("notFound", RequestSummary.From(Movie(TimeSpan.FromDays(3)), asked, Now)!.State);

        asked.SearchedAt = Now - TimeSpan.FromMinutes(1);
        var r = RequestSummary.From(Movie(TimeSpan.FromDays(3)), asked, Now)!;
        Assert.Equal("searching", r.State);
        Assert.Equal("someone", r.RequestedBy);
        Assert.Equal(Now - TimeSpan.FromDays(2), r.RequestedAt);
    }

    [Fact]
    public void RecordsSayWhoAndWhen()
    {
        var r = RequestSummary.From(Movie(TimeSpan.FromDays(3)), Asked(TimeSpan.FromDays(1)), Now)!;
        Assert.Equal("someone", r.RequestedBy);
        Assert.Equal(Now - TimeSpan.FromDays(1), r.RequestedAt);

        // not requested through Discover: no requester, and jellyboost-grab does not say when it took the title
        var direct = RequestSummary.From(new GrabMedia { MediaType = "movie", Wanted = true }, null, Now)!;
        Assert.Null(direct.RequestedBy);
        Assert.Null(direct.RequestedAt);
    }

    [Fact]
    public void NothingWhenNotWantedThereOrDownloading()
    {
        Assert.Null(RequestSummary.From(new GrabMedia { MediaType = "movie", Wanted = false }, null, Now));
        Assert.Null(RequestSummary.From(new GrabMedia { MediaType = "movie", Wanted = true, HasFile = true }, null, Now));
        var downloading = Movie(TimeSpan.FromDays(1));
        downloading.Queue.Add(new GrabQueueItem { Download = new GrabDownload { State = "downloading" } });
        Assert.Null(RequestSummary.From(downloading, null, Now));
    }

    [Fact]
    public void SeriesLookAtTheWantedSeasons()
    {
        GrabMedia Tv(params GrabSeason[] s) => new() { MediaType = "tv", Added = Now - TimeSpan.FromDays(10), Seasons = s.ToList() };
        GrabSeason S(int n, bool wanted, int onDisk, int aired, int total) => new() { Season = n, Wanted = wanted, OnDisk = onDisk, Aired = aired, Episodes = total };

        var waiting = RequestSummary.From(Tv(S(1, true, 8, 8, 8), S(2, true, 0, 0, 10)), null, Now)!;
        Assert.Equal("unreleased", waiting.State);
        Assert.Equal(new[] { 2 }, waiting.Seasons);

        var missing = RequestSummary.From(Tv(S(1, true, 3, 8, 8), S(2, true, 0, 0, 10)), null, Now)!;
        Assert.Equal("notFound", missing.State); // S1 has aired and is incomplete
        Assert.Equal(new[] { 1, 2 }, missing.Seasons);

        Assert.Null(RequestSummary.From(Tv(S(1, true, 8, 8, 8), S(2, false, 0, 0, 8)), null, Now));
    }
}
