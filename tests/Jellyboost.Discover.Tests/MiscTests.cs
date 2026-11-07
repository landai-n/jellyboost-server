using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyboost.Discover.Clients;
using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Grab;
using Jellyboost.Grab;
using Jellyboost.Grab.Tests;
using Jellyboost.Discover.Tmdb;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class MiscTests
{
    [Fact]
    public void EscapeCoversCharactersTmdbRejects()
    {
        Assert.Equal("Don%27t%20Look%20Up%21%20%28x%29%2A%26", ApiClient.Escape("Don't Look Up! (x)*&"));
    }

    [Fact]
    public void DiscoverQueryUsesTheRightDateFields()
    {
        var cfg = new JellyboostDiscoverConfiguration { Region = "FR", NewReleaseDays = 90, MinVoteCount = 10 };
        var today = new DateTime(2026, 11, 2);
        var movie = FeedService.DiscoverQuery(new JellyboostDiscoverRowConfig { Kind = RowKinds.New, ProviderId = 8 }, "movie", 2, cfg, today, "fr");
        Assert.Equal("2026-08-04", movie["primary_release_date.gte"]);
        Assert.Equal("2026-11-02", movie["primary_release_date.lte"]);
        Assert.Equal("8", movie["with_watch_providers"]);
        Assert.Equal("FR", movie["watch_region"]);
        Assert.Equal("2", movie["page"]);
        Assert.Equal("fr", movie["language"]);

        var tv = FeedService.DiscoverQuery(new JellyboostDiscoverRowConfig { Kind = RowKinds.Popular, ProviderId = 119 }, "tv", 1, cfg, today, "fr");
        Assert.Equal("2024-11-02", tv["first_air_date.gte"]);
        Assert.False(tv.ContainsKey("primary_release_date.gte"));
    }

    [Fact]
    public void DefaultRowsHaveUniqueIdsAndNetflixTop10()
    {
        var rows = JellyboostDiscoverConfiguration.DefaultRows(JellyboostDiscoverConfiguration.DefaultServices());
        Assert.Equal(rows.Count, rows.Select(r => r.Id).Distinct().Count());
        Assert.Contains(rows, r => r.Kind == RowKinds.Top10 && r.ProviderId == 8);
        Assert.DoesNotContain(rows, r => r.Kind == RowKinds.Top10 && r.ProviderId != 8);
    }

    [Theory]
    [InlineData("all", null, "all")]
    [InlineData("all", "movie", "movie")]
    [InlineData("all", "tv", "tv")]
    [InlineData("movie", "movie", "movie")]
    [InlineData("movie", "tv", null)]
    [InlineData("tv", "movie", null)]
    [InlineData("all", "person", null)]
    public void RowTypeNarrowsToTheRequestedType(string rowType, string? type, string? expected)
    {
        Assert.Equal(expected, FeedService.RowType(rowType, type));
    }

    [Fact]
    public void HomeRowDefaultsToTheEnd()
    {
        var cfg = new JellyboostDiscoverConfiguration();
        Assert.True(cfg.ShowOnHome);
        Assert.Equal(-1, cfg.HomePosition);
    }

    [Theory]
    [InlineData("movie", "popular", "popularity.desc", null, null)]
    [InlineData("movie", "recent", "primary_release_date.desc", "primary_release_date.lte", "10")]
    [InlineData("tv", "recent", "first_air_date.desc", "first_air_date.lte", "10")]
    [InlineData("movie", "rated", "vote_average.desc", null, "300")]
    [InlineData("tv", "rated", "vote_average.desc", null, "150")]
    public void CatalogQueryMapsSorts(string type, string sort, string sortBy, string? dateKey, string? votes)
    {
        var cfg = new JellyboostDiscoverConfiguration { Region = "FR", MinVoteCount = 10 };
        var q = FeedService.CatalogQuery(8, type, sort, null, 3, cfg, new DateTime(2026, 11, 2), "fr");
        Assert.Equal(sortBy, q["sort_by"]);
        Assert.Equal("8", q["with_watch_providers"]);
        Assert.Equal("FR", q["watch_region"]);
        Assert.Equal("3", q["page"]);
        Assert.False(q.ContainsKey("with_genres"));
        if (dateKey is null)
        {
            Assert.DoesNotContain(q.Keys, k => k.Contains("date", StringComparison.Ordinal));
        }
        else
        {
            Assert.Equal("2026-11-02", q[dateKey]);
        }

        Assert.Equal(votes, q.GetValueOrDefault("vote_count.gte"));
    }

    [Fact]
    public void CatalogQueryAddsGenre()
    {
        var q = FeedService.CatalogQuery(119, "tv", "popular", 35, 1, new JellyboostDiscoverConfiguration(), DateTime.UtcNow, "fr");
        Assert.Equal("35", q["with_genres"]);
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public List<(HttpRequestMessage Req, string? Body)> Calls { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Reply { get; set; } = _ => new(HttpStatusCode.OK) { Content = new StringContent("{}") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return Reply(request);
        }
    }

    private sealed class Factory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _h;
        public Factory(HttpMessageHandler h) => _h = h;
        public HttpClient CreateClient(string name) => new(_h, disposeHandler: false);
    }

    private static (TmdbClient, Recorder) Tmdb(string token)
    {
        var rec = new Recorder();
        return (new TmdbClient(new Factory(rec), () => new TmdbOptions { Url = "https://tmdb.test/3/", Token = token }, NullLogger<TmdbClient>.Instance), rec);
    }

    [Fact]
    public async Task TmdbSendsReadTokensAsBearerAndKeysInTheQuery()
    {
        var (c, rec) = Tmdb("eyJhbGciOi.payload.sig");
        await c.SearchAsync("Don't Look Up", "en", CancellationToken.None);
        var req = rec.Calls[0].Req;
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
        Assert.StartsWith("https://tmdb.test/3/search/multi?query=Don%27t%20Look%20Up&", req.RequestUri!.AbsoluteUri);

        (c, rec) = Tmdb("0123456789abcdef");
        await c.DetailsAsync("tv", 42, "fr", CancellationToken.None);
        req = rec.Calls[0].Req;
        Assert.Null(req.Headers.Authorization);
        Assert.Contains("/3/tv/42?language=fr&append_to_response=watch%2Fproviders%2Cexternal_ids&api_key=0123456789abcdef", req.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task TitleSearchAsksForOneMediaTypeAndPage()
    {
        var (c, rec) = Tmdb("eyJhbGciOi.payload.sig");
        await c.SearchTitlesAsync("tv", "Derry & co", "fr", 3, CancellationToken.None);
        Assert.Equal("https://tmdb.test/3/search/tv?query=Derry%20%26%20co&page=3&include_adult=false&language=fr", rec.Calls[0].Req.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task RecommendationsAskForTheTitlesFirstPage()
    {
        var (c, rec) = Tmdb("eyJhbGciOi.payload.sig");
        rec.Reply = _ => new(HttpStatusCode.OK) { Content = new StringContent("{\"page\":1,\"results\":[{\"id\":5,\"title\":\"Five\"}]}") };
        var page = await c.RecommendationsAsync("movie", 42, "fr", CancellationToken.None);
        Assert.Equal("https://tmdb.test/3/movie/42/recommendations?language=fr&page=1", rec.Calls[0].Req.RequestUri!.AbsoluteUri);
        Assert.Equal(5, page.Results.Single().Id);
        await c.RecommendationsAsync("movie", 42, "fr", CancellationToken.None, page: 2);
        Assert.EndsWith("recommendations?language=fr&page=2", rec.Calls[1].Req.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task ErrorsCarryTheServiceMessage()
    {
        var (c, rec) = Tmdb("key");
        rec.Reply = _ => new(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"status_code\":7,\"status_message\":\"Invalid API key.\"}") };
        var e = await Assert.ThrowsAsync<ServiceException>(() => c.SearchAsync("x", "en", CancellationToken.None));
        Assert.Equal(HttpStatusCode.Unauthorized, e.Status);
        Assert.Equal("TMDB: Invalid API key.", e.Message);

        Assert.Equal("Path is invalid. Quality profile does not exist", ApiClient.ErrorMessage("[{\"errorMessage\":\"Path is invalid.\"},{\"errorMessage\":\"Quality profile does not exist\"}]"));
        Assert.Null(ApiClient.ErrorMessage("<html>"));
    }

    [Fact]
    public void TmdbDetailsReadWatchProvidersAndTvdbId()
    {
        var d = JsonSerializer.Deserialize<TmdbDetails>("""
            {"id":1,"name":"Show","first_air_date":"2020-01-02","external_ids":{"tvdb_id":77},
             "watch/providers":{"results":{"FR":{"flatrate":[{"provider_id":8,"provider_name":"Netflix","logo_path":"/n.png"}]}}},
             "seasons":[{"season_number":1,"episode_count":8,"air_date":"2020-01-02"}]}
            """)!;
        Assert.Equal(77, d.ExternalIds!.TvdbId);
        Assert.Equal(8, d.Flatrate("fr").Single().Id);
        Assert.Empty(d.Flatrate("US"));
        Assert.Equal("2020-01-02", d.Date);
        Assert.Equal(8, d.Seasons!.Single().EpisodeCount);
    }

    private static (GrabLibrary, FakeGrab) Library(bool configured = true)
    {
        var fake = new FakeGrab();
        var client = new GrabClient(fake, new StaticGrabConnectionProvider(configured ? new GrabConnection(FakeGrab.Url, FakeGrab.Token) : null), NullLogger<GrabClient>.Instance);
        return (new GrabLibrary(client, NullLogger<GrabLibrary>.Instance), fake);
    }

    [Fact]
    public async Task NewMovieIsAddedByTmdbIdAndSearched()
    {
        var (lib, fake) = Library();

        await lib.RequestMovieAsync(7, "alice", CancellationToken.None);

        Assert.Equal("kind=movie&tmdb=7", fake.Requests[0].Query);
        Assert.Equal("Bearer " + FakeGrab.Token, fake.Requests[0].Auth);
        var post = fake.Requests[1];
        Assert.Equal("POST /titles", post.Route);
        var j = JsonNode.Parse(post.Body)!;
        Assert.Equal(("movie", 7, "alice"), ((string?)j["kind"], (int)j["tmdbId"]!, (string?)j["requestedBy"]));
        Assert.Null(j["seasons"]);
        Assert.True(fake.Titles.Single().Wanted);
    }

    [Fact]
    public async Task ExistingMovieIsWantedAgain()
    {
        var (lib, fake) = Library();
        fake.AddMovie(3, 7, "Animals", wanted: false);

        await lib.RequestMovieAsync(7, null, CancellationToken.None);

        Assert.Equal("POST /titles", fake.Requests[^1].Route);
        Assert.True(fake.Titles.Single().Wanted);
    }

    [Fact]
    public async Task AvailableMovieIsRefused()
    {
        var (lib, fake) = Library();
        fake.AddMovie(3, 7, "Animals", path: "/media/movies/Animals/a.mkv");

        var e = await Assert.ThrowsAsync<ServiceException>(() => lib.RequestMovieAsync(7, null, CancellationToken.None));

        Assert.Equal(HttpStatusCode.Conflict, e.Status);
        Assert.DoesNotContain(fake.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task SeriesAreRequestedByTmdbIdWithOnlyTheSeasonsAsked()
    {
        var (lib, fake) = Library();

        await lib.RequestSeriesAsync(77, new[] { 2 }, "alice", CancellationToken.None);
        await lib.RequestSeriesAsync(78, null, "alice", CancellationToken.None);

        Assert.Equal("""{"kind":"series","tmdbId":77,"seasons":[2],"requestedBy":"alice"}""", fake.Requests[0].Body);
        Assert.Equal("""{"kind":"series","tmdbId":78,"requestedBy":"alice"}""", fake.Requests[1].Body); // no seasons: all of them
        Assert.DoesNotContain(fake.Requests, r => r.Path.Contains("tvdb", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SearchingAgainSearchesTheTitle_OrEachSeasonAskedFor()
    {
        var (lib, fake) = Library();
        fake.AddSeries(9, 77, "Show", 3, 2, wanted: true);
        var map = await lib.GetAsync(CancellationToken.None);
        fake.Reset();

        await lib.SearchAsync(map["tv:77"], new[] { 3, 1 }, CancellationToken.None);
        await lib.SearchAsync(map["tv:77"], null, CancellationToken.None);

        Assert.Equal(
            ["""{"season":1,"download":true}""", """{"season":3,"download":true}""", """{"download":true}"""],
            fake.Requests.Where(r => r.Path == "/titles/9/search").Select(r => r.Body));
    }

    [Fact]
    public async Task FailuresBecomeTheMessagesDiscoverShows()
    {
        var (lib, fake) = Library();
        fake.Down = true;
        var down = await Assert.ThrowsAsync<ServiceException>(() => lib.RequestSeriesAsync(1, null, null, CancellationToken.None));
        Assert.Equal(HttpStatusCode.BadGateway, down.Status);

        var (unconfigured, _) = Library(configured: false);
        var e = await Assert.ThrowsAsync<ServiceException>(() => unconfigured.RequestSeriesAsync(1, null, null, CancellationToken.None));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, e.Status);
        Assert.Contains("jellyboost-grab", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SnapshotMapsTitlesAndDownloadsToTmdbIds_AndIsCached()
    {
        var (lib, fake) = Library();
        var show = fake.AddSeries(9, 77, "Show", 2, 2, wanted: true, pathOf: (s, e) => s == 1 ? $"/media/series/Show/S{s}E{e}.mkv" : null);
        fake.AddMovie(3, 7, "Animals");
        fake.Titles.Add(new GrabTitle { Id = 4, Kind = "movie", TmdbId = 0 }); // no TMDB id: left out
        fake.Downloads.Add(new GrabDownload { Id = 1, TitleId = 3, Purpose = "missing", State = "downloading", Size = 1000, SizeLeft = 250 });
        fake.Downloads.Add(new GrabDownload { Id = 2, TitleId = 9, Purpose = "missing", State = "downloading", Size = 100, SizeLeft = 50, EpisodeIds = [show.Episodes.Items[2].Id] });

        var map = await lib.GetAsync(CancellationToken.None);

        Assert.Equal(["movie:7", "tv:77"], map.Keys.Order());
        Assert.Equal(0.75, DownloadSummary.From(map["movie:7"].Queue)!.Progress, 3);
        var tv = map["tv:77"];
        Assert.Equal([1, 2], tv.Seasons.Select(s => s.Season)); // read in full: it is being fetched
        Assert.Equal([2], DownloadSummary.From(tv.Queue)!.Seasons);
        Assert.Equal([2], tv.WantedSeasons.Select(s => s.Season)); // season 1 is complete
        Assert.Contains(fake.Requests, r => r.Route == "GET /downloads" && r.Query == "state=active");

        // within the cache times, nothing is fetched again
        var calls = fake.Requests.Count;
        await lib.GetAsync(CancellationToken.None);
        Assert.Equal(calls, fake.Requests.Count);

        // a request forgets the cache
        lib.Invalidate();
        await lib.GetAsync(CancellationToken.None);
        Assert.True(fake.Requests.Count > calls);
    }

    [Fact]
    public async Task AnUnconfiguredOrUnreachableJellyboostGrab_IsEmptyOrKeepsTheLastData()
    {
        var (none, fakeNone) = Library(configured: false);
        Assert.Empty(await none.GetAsync(CancellationToken.None));
        Assert.Empty(fakeNone.Requests);

        var (lib, fake) = Library();
        fake.AddMovie(3, 7, "Animals");
        Assert.Single(await lib.GetAsync(CancellationToken.None));
        fake.Down = true;
        lib.Invalidate();
        Assert.Single(await lib.GetAsync(CancellationToken.None)); // the last data
    }
}
