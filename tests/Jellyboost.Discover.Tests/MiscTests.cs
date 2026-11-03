using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyboost.Discover.Arr;
using Jellyboost.Discover.Clients;
using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Feeds;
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

    private static readonly ArrInstanceOptions ArrOpts = new() { Url = "http://arr:7878", ApiKey = "k", QualityProfileId = 4, RootFolder = "/movies/" };

    private static (ArrLibrary, Recorder) Arr(Func<HttpRequestMessage, HttpResponseMessage> reply)
    {
        var rec = new Recorder { Reply = reply };
        var f = new Factory(rec);
        var radarr = new ArrClient(ArrKind.Radarr, f, () => ArrOpts, NullLogger<ArrClient>.Instance);
        var sonarr = new ArrClient(ArrKind.Sonarr, f, () => new ArrInstanceOptions { Url = "http://arr:8989", ApiKey = "k", QualityProfileId = 6, RootFolder = "/tv/" }, NullLogger<ArrClient>.Instance);
        return (new ArrLibrary(radarr, sonarr, NullLogger<ArrLibrary>.Instance), rec);
    }

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    [Fact]
    public async Task NewMovieIsAddedWithTheDefaultsAndSearched()
    {
        var (lib, rec) = Arr(r => r.RequestUri!.AbsolutePath switch
        {
            "/api/v3/movie" when r.Method == HttpMethod.Get => Ok("[]"),
            "/api/v3/movie/lookup/tmdb" => Ok("{\"title\":\"Animals\",\"tmdbId\":7,\"year\":2026,\"images\":[]}"),
            _ => Ok("{}"),
        });
        await lib.RequestMovieAsync(7, CancellationToken.None);

        Assert.Equal("http://arr:7878/api/v3/movie?tmdbId=7", rec.Calls[0].Req.RequestUri!.ToString());
        Assert.Equal("k", rec.Calls[0].Req.Headers.GetValues("X-Api-Key").Single());
        var (post, body) = rec.Calls[2];
        Assert.Equal(HttpMethod.Post, post.Method);
        var j = JsonNode.Parse(body!)!;
        Assert.Equal("Animals", (string?)j["title"]);
        Assert.Equal(4, (int)j["qualityProfileId"]!);
        Assert.Equal("/movies/", (string?)j["rootFolderPath"]);
        Assert.True((bool)j["monitored"]!);
        Assert.Equal("released", (string?)j["minimumAvailability"]);
        Assert.True((bool)j["addOptions"]!["searchForMovie"]!);
        Assert.NotNull(j["images"]); // the lookup goes back untouched
    }

    [Fact]
    public async Task ExistingMovieIsMonitoredAndSearched()
    {
        var (lib, rec) = Arr(r => r.Method == HttpMethod.Get ? Ok("[{\"id\":3,\"tmdbId\":7,\"monitored\":false,\"hasFile\":false,\"path\":\"/movies/A\"}]") : Ok("{}"));
        await lib.RequestMovieAsync(7, CancellationToken.None);

        Assert.Equal(HttpMethod.Put, rec.Calls[1].Req.Method);
        Assert.Equal("/api/v3/movie/3", rec.Calls[1].Req.RequestUri!.AbsolutePath);
        Assert.Contains("\"path\":\"/movies/A\"", rec.Calls[1].Body);
        Assert.Contains("\"monitored\":true", rec.Calls[1].Body);
        Assert.Equal("{\"name\":\"MoviesSearch\",\"movieIds\":[3]}", rec.Calls[2].Body);
    }

    [Fact]
    public async Task AvailableMovieIsRefused()
    {
        var (lib, _) = Arr(_ => Ok("[{\"id\":3,\"monitored\":true,\"hasFile\":true}]"));
        var e = await Assert.ThrowsAsync<ServiceException>(() => lib.RequestMovieAsync(7, CancellationToken.None));
        Assert.Equal(HttpStatusCode.Conflict, e.Status);
    }

    [Fact]
    public async Task NewSeriesMonitorsOnlyTheRequestedSeasons()
    {
        var (lib, rec) = Arr(r => r.RequestUri!.AbsolutePath switch
        {
            "/api/v3/series" when r.Method == HttpMethod.Get => Ok("[]"),
            "/api/v3/series/lookup" => Ok("[{\"title\":\"Show\",\"tvdbId\":77,\"seasons\":[{\"seasonNumber\":0,\"monitored\":true},{\"seasonNumber\":1,\"monitored\":true},{\"seasonNumber\":2,\"monitored\":true}]}]"),
            _ => Ok("{}"),
        });
        await lib.RequestSeriesAsync(77, new[] { 2 }, CancellationToken.None);

        Assert.Equal("http://arr:8989/api/v3/series?tvdbId=77", rec.Calls[0].Req.RequestUri!.ToString());
        Assert.Equal("term=tvdb:77", rec.Calls[1].Req.RequestUri!.Query.TrimStart('?'));
        var j = JsonNode.Parse(rec.Calls[2].Body!)!;
        Assert.Equal(new[] { false, false, true }, j["seasons"]!.AsArray().Select(s => (bool)s!["monitored"]!));
        Assert.Equal(6, (int)j["qualityProfileId"]!);
        Assert.Equal("/tv/", (string?)j["rootFolderPath"]);
        Assert.Equal("none", (string?)j["monitorNewItems"]);
        Assert.True((bool)j["addOptions"]!["searchForMissingEpisodes"]!);
        Assert.Null(j["addOptions"]!["monitor"]);
    }

    [Fact]
    public async Task ExistingSeriesGainsSeasonsAndSearchesThem()
    {
        var (lib, rec) = Arr(r => r.Method == HttpMethod.Get
            ? Ok("[{\"id\":9,\"tvdbId\":77,\"seasons\":[{\"seasonNumber\":1,\"monitored\":true},{\"seasonNumber\":2,\"monitored\":false},{\"seasonNumber\":3,\"monitored\":false}]}]")
            : Ok("{}"));
        await lib.RequestSeriesAsync(77, new[] { 3 }, CancellationToken.None);

        var put = rec.Calls[1];
        Assert.Equal("/api/v3/series/9", put.Req.RequestUri!.AbsolutePath);
        var j = JsonNode.Parse(put.Body!)!;
        Assert.Equal(new[] { true, false, true }, j["seasons"]!.AsArray().Select(s => (bool)s!["monitored"]!)); // season 1 stays
        Assert.Equal("{\"name\":\"SeasonSearch\",\"seriesId\":9,\"seasonNumber\":3}", rec.Calls[2].Body);
    }

    [Fact]
    public async Task AddingNeedsAProfileAndRootFolder()
    {
        var rec = new Recorder { Reply = r => r.Method == HttpMethod.Get ? Ok("[]") : Ok("{}") };
        var radarr = new ArrClient(ArrKind.Radarr, new Factory(rec), () => new ArrInstanceOptions { Url = "http://arr", ApiKey = "k" }, NullLogger<ArrClient>.Instance);
        var lib = new ArrLibrary(radarr, radarr, NullLogger<ArrLibrary>.Instance);
        var e = await Assert.ThrowsAsync<ServiceException>(() => lib.RequestMovieAsync(7, CancellationToken.None));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, e.Status);
        Assert.Contains("quality profile", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SnapshotMapsQueuesToTmdbIdsAndSkipsUnconfigured()
    {
        var rec = new Recorder
        {
            Reply = r => r.RequestUri!.AbsolutePath switch
            {
                "/api/v3/movie" => Ok("[{\"id\":3,\"tmdbId\":7,\"monitored\":true,\"isAvailable\":true},{\"id\":4,\"tmdbId\":0}]"),
                "/api/v3/queue" => Ok("{\"totalRecords\":2,\"records\":[{\"movieId\":3,\"downloadId\":\"a\",\"status\":\"downloading\",\"size\":1000.0,\"sizeleft\":250.0},{\"movieId\":99}]}"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            },
        };
        var f = new Factory(rec);
        var lib = new ArrLibrary(
            new ArrClient(ArrKind.Radarr, f, () => ArrOpts, NullLogger<ArrClient>.Instance),
            new ArrClient(ArrKind.Sonarr, f, () => new ArrInstanceOptions(), NullLogger<ArrClient>.Instance),
            NullLogger<ArrLibrary>.Instance);
        var map = await lib.GetAsync(CancellationToken.None);

        var m = Assert.Single(map).Value;
        Assert.Equal(7, m.TmdbId);
        Assert.Equal(0.75, DownloadSummary.From(m.Queue)!.Progress, 3);
        Assert.DoesNotContain(rec.Calls, c => c.Req.RequestUri!.Port == 8989);

        // something downloads: Radarr is asked to refresh it from the download client
        Assert.Single(rec.Calls, c => c.Req.Method == HttpMethod.Post && c.Body == "{\"name\":\"RefreshMonitoredDownloads\"}");

        // within the cache times, nothing is fetched again
        var calls = rec.Calls.Count;
        await lib.GetAsync(CancellationToken.None);
        Assert.Equal(calls, rec.Calls.Count);
    }
}
