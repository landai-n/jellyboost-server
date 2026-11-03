using Jellyboost.Discover.Arr;
using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Storage;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class RequestTests
{
    private static readonly DateTime Now = new(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc);

    private static ArrMedia Movie(TimeSpan addedAgo, bool available = true) => new()
    {
        MediaType = "movie", Monitored = true, IsAvailable = available, Added = Now - addedAgo,
    };

    private static RequestRecord Asked(TimeSpan ago) => new() { UserName = "someone", At = Now - ago };

    [Fact]
    public void MovieStates()
    {
        Assert.Equal("searching", RequestSummary.From(Movie(TimeSpan.FromMinutes(1)), null, Now)!.State);
        // the search Radarr ran on add is over and nothing was grabbed
        Assert.Equal("notFound", RequestSummary.From(Movie(TimeSpan.FromMinutes(5)), null, Now)!.State);
        Assert.Equal("notFound", RequestSummary.From(Movie(TimeSpan.FromHours(3)), null, Now)!.State);
        Assert.Equal("unreleased", RequestSummary.From(Movie(TimeSpan.FromHours(3), available: false), null, Now)!.State);
        // asked again just now: searching again
        Assert.Equal("searching", RequestSummary.From(Movie(TimeSpan.FromDays(300)), Asked(TimeSpan.FromMinutes(1)), Now)!.State);
    }

    [Fact]
    public void ARunningSearchCommandMeansSearching()
    {
        var m = Movie(TimeSpan.FromDays(3));
        m.Searching = true;
        Assert.Equal("searching", RequestSummary.From(m, null, Now)!.State);
    }

    [Fact]
    public void ActiveSearchCommandsAreTiedToTheirTitle()
    {
        ArrCommand Cmd(string name, string status, int? seriesId = null, params int[] movieIds)
            => new() { Name = name, Status = status, Body = new ArrCommandBody { SeriesId = seriesId, MovieIds = movieIds.ToList() } };

        var movies = new[] { new RadarrMovie { Id = 1, TmdbId = 11, Monitored = true }, new RadarrMovie { Id = 2, TmdbId = 22, Monitored = true } };
        var m = ArrLibrary.FromRadarr(movies, Array.Empty<ArrQueueItem>(), new[] { Cmd("MoviesSearch", "started", null, 1), Cmd("MoviesSearch", "completed", null, 2) });
        Assert.True(m["movie:11"].Searching);
        Assert.False(m["movie:22"].Searching);

        var series = new[] { new SonarrSeries { Id = 5, TmdbId = 55 }, new SonarrSeries { Id = 6, TmdbId = 66 } };
        var s = ArrLibrary.FromSonarr(series, Array.Empty<ArrQueueItem>(), new[] { Cmd("SeasonSearch", "queued", 5), Cmd("RefreshSeries", "started", 6) });
        Assert.True(s["tv:55"].Searching);
        Assert.False(s["tv:66"].Searching);
    }

    [Fact]
    public void SearchAgainCommands()
    {
        var tv = new ArrMedia { MediaType = "tv", ArrId = 72 };
        string Show(IEnumerable<System.Text.Json.Nodes.JsonObject> c) => string.Join(" ", c.Select(x => x.ToJsonString()));

        Assert.Equal("""{"name":"SeriesSearch","seriesId":72}""", Show(ArrLibrary.SearchCommandsFor(tv, null)));
        Assert.Equal("""{"name":"SeriesSearch","seriesId":72}""", Show(ArrLibrary.SearchCommandsFor(tv, new List<int>())));
        Assert.Equal(
            """{"name":"SeasonSearch","seriesId":72,"seasonNumber":1} {"name":"SeasonSearch","seriesId":72,"seasonNumber":3}""",
            Show(ArrLibrary.SearchCommandsFor(tv, new List<int> { 3, 1, 3 })));
        Assert.Equal("""{"name":"MoviesSearch","movieIds":[5]}""", Show(ArrLibrary.SearchCommandsFor(new ArrMedia { MediaType = "movie", ArrId = 5 }, new List<int> { 1 })));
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

        // added in Radarr directly: no requester, dated by Radarr
        var direct = RequestSummary.From(Movie(TimeSpan.FromDays(3)), null, Now)!;
        Assert.Null(direct.RequestedBy);
        Assert.Equal(Now - TimeSpan.FromDays(3), direct.RequestedAt);
    }

    [Fact]
    public void NothingWhenNotWantedThereOrDownloading()
    {
        Assert.Null(RequestSummary.From(new ArrMedia { MediaType = "movie", Monitored = false }, null, Now));
        Assert.Null(RequestSummary.From(new ArrMedia { MediaType = "movie", Monitored = true, HasFile = true }, null, Now));
        var downloading = Movie(TimeSpan.FromDays(1));
        downloading.Queue.Add(new ArrQueueItem { Status = "downloading" });
        Assert.Null(RequestSummary.From(downloading, null, Now));
    }

    [Fact]
    public void SeriesLookAtTheWantedSeasons()
    {
        ArrMedia Tv(params ArrSeason[] s) => new() { MediaType = "tv", Added = Now - TimeSpan.FromDays(10), Seasons = s.ToList() };
        ArrSeason S(int n, bool monitored, int files, int aired, int total) => new() { SeasonNumber = n, Monitored = monitored, Files = files, Aired = aired, Total = total };

        var waiting = RequestSummary.From(Tv(S(1, true, 8, 8, 8), S(2, true, 0, 0, 10)), null, Now)!;
        Assert.Equal("unreleased", waiting.State);
        Assert.Equal(new[] { 2 }, waiting.Seasons);

        var missing = RequestSummary.From(Tv(S(1, true, 3, 8, 8), S(2, true, 0, 0, 10)), null, Now)!;
        Assert.Equal("notFound", missing.State); // S1 has aired and is incomplete
        Assert.Equal(new[] { 1, 2 }, missing.Seasons);

        Assert.Null(RequestSummary.From(Tv(S(1, true, 8, 8, 8), S(2, false, 0, 0, 8)), null, Now));
    }
}
