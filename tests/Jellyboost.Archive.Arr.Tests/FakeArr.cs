using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyboost.Archive.Arr.Tests;

public sealed record Req(string Method, string Path, string Query, JsonNode? Body);

/// <summary>In-memory Radarr + Sonarr + arr-releases behind one HttpMessageHandler.</summary>
public sealed class FakeArr : HttpMessageHandler, IHttpClientFactory
{
    public const string SonarrUrl = "http://sonarr:8989";
    public const string RadarrUrl = "http://radarr:7878";
    public const string ReleasesUrl = "http://releases:8080";

    public List<Req> Requests { get; } = [];

    public bool Down { get; set; }

    public bool ReleasesDown { get; set; }

    public JsonArray Movies { get; } = [];

    public JsonArray MovieFiles { get; } = [];

    public JsonArray Series { get; } = [];

    public JsonArray EpisodeFiles { get; } = [];

    public JsonArray Episodes { get; } = [];

    /// <summary>Runs when a RescanSeries / RescanMovie command is posted (the arr re-imports).</summary>
    public Action<JsonNode>? OnRescan { get; set; }

    public static FakeArr Seeded()
    {
        var f = new FakeArr();
        f.Movies.Add(JsonNode.Parse("""{"id":3,"title":"Heat","tmdbId":949,"imdbId":"tt0113277","path":"/movies/Heat (1995)","monitored":true,"hasFile":true,"qualityProfileId":4}"""));
        f.MovieFiles.Add(JsonNode.Parse("""{"id":30,"movieId":3,"relativePath":"Heat (1995) Bluray-1080p.mkv","path":"/movies/Heat (1995)/Heat (1995) Bluray-1080p.mkv","size":8000,"sceneName":"Heat.1995","quality":{"quality":{"name":"Bluray-1080p"}},"customFormats":[{"id":1,"name":"x265"}],"customFormatScore":50}"""));
        f.Series.Add(JsonNode.Parse("""{"id":7,"title":"Show","tvdbId":123,"path":"/tv/Show (2020)","monitored":true}"""));
        f.Series.Add(JsonNode.Parse("""{"id":8,"title":"Other","tvdbId":456,"path":"/tv/Other","monitored":true}"""));
        // S01E01 file 70, S01E02-E03 (multi-episode) file 71, S01E04 file 72 (already unmonitored), S01E05 no file monitored.
        f.EpisodeFiles.Add(JsonNode.Parse("""{"id":70,"seriesId":7,"relativePath":"Season 01/Show - S01E01.mkv","quality":{"quality":{"name":"WEBDL-1080p"}},"size":10,"customFormats":[]}"""));
        f.EpisodeFiles.Add(JsonNode.Parse("""{"id":71,"seriesId":7,"relativePath":"Season 01/Show - S01E02-E03.mkv","quality":{"quality":{"name":"WEBDL-720p"}},"size":20,"customFormats":[{"id":2,"name":"HDR"}]}"""));
        f.EpisodeFiles.Add(JsonNode.Parse("""{"id":72,"seriesId":7,"relativePath":"Season 01/Show - S01E04.mkv","quality":{"quality":{"name":"WEBDL-1080p"}},"size":30,"customFormats":[]}"""));
        f.Episodes.Add(JsonNode.Parse("""{"id":101,"seriesId":7,"seasonNumber":1,"episodeNumber":1,"monitored":true,"episodeFileId":70,"hasFile":true}"""));
        f.Episodes.Add(JsonNode.Parse("""{"id":102,"seriesId":7,"seasonNumber":1,"episodeNumber":2,"monitored":true,"episodeFileId":71,"hasFile":true}"""));
        f.Episodes.Add(JsonNode.Parse("""{"id":103,"seriesId":7,"seasonNumber":1,"episodeNumber":3,"monitored":true,"episodeFileId":71,"hasFile":true}"""));
        f.Episodes.Add(JsonNode.Parse("""{"id":104,"seriesId":7,"seasonNumber":1,"episodeNumber":4,"monitored":false,"episodeFileId":72,"hasFile":true}"""));
        f.Episodes.Add(JsonNode.Parse("""{"id":105,"seriesId":7,"seasonNumber":1,"episodeNumber":5,"monitored":true,"episodeFileId":0,"hasFile":false}"""));
        return f;
    }

    public JsonNode Episode(int id) => Episodes.First(e => e!["id"]!.GetValue<int>() == id)!;

    public JsonNode SeriesNode(int id) => Series.First(e => e!["id"]!.GetValue<int>() == id)!;

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    public IEnumerable<Req> Writes => Requests.Where(r => r.Method != "GET" && !r.Path.StartsWith("releases", StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct));
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath;
        var req = new Req(request.Method.Method, uri.Host + path, uri.Query, body);
        Requests.Add(req);
        var host = uri.Host;
        if (host == "releases" ? ReleasesDown : Down)
        {
            throw new HttpRequestException("connection refused");
        }

        if (host == "releases")
        {
            if (request.Headers.Authorization?.ToString() != "Bearer tok")
            {
                return Json(HttpStatusCode.Unauthorized, new JsonObject());
            }

            var paths = body!["paths"]!.AsArray().Select(p => p!.GetValue<string>()).ToList();
            var items = new JsonArray();
            foreach (var p in paths)
            {
                items.Add(new JsonObject { ["path"] = p, ["tier"] = "T2", ["tierLabel"] = "1080p", ["effectiveTier"] = "T2", ["effectiveLabel"] = "1080p", ["app"] = p.Contains("movies") ? "radarr" : "sonarr", ["id"] = 5 });
            }

            return Json(HttpStatusCode.OK, new JsonObject { ["items"] = items });
        }

        if (!request.Headers.TryGetValues("X-Api-Key", out var key) || key.First() != "k")
        {
            return Json(HttpStatusCode.Unauthorized, new JsonObject());
        }

        var p2 = path.Replace("/api/v3/", string.Empty);
        var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var m = request.Method.Method;
        if (host == "radarr")
        {
            return Radarr(m, p2, q, body);
        }

        return Sonarr(m, p2, q, body);
    }

    private static HttpResponseMessage Json(HttpStatusCode code, JsonNode node)
        => new(code) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private static JsonArray Where(JsonArray src, Func<JsonNode, bool> f) => new(src.Where(n => f(n!)).Select(n => JsonNode.Parse(n!.ToJsonString())).ToArray());

    private HttpResponseMessage Radarr(string m, string p, System.Collections.Specialized.NameValueCollection q, JsonNode? body)
    {
        if (m == "GET" && p == "movie")
        {
            return Json(HttpStatusCode.OK, q["tmdbId"] is { } t ? Where(Movies, x => x["tmdbId"]!.ToString() == t) : Where(Movies, _ => true));
        }

        if (m == "GET" && p.StartsWith("movie/", StringComparison.Ordinal))
        {
            var id = p["movie/".Length..];
            return Json(HttpStatusCode.OK, JsonNode.Parse(Movies.First(x => x!["id"]!.ToString() == id)!.ToJsonString())!);
        }

        if (m == "GET" && p == "moviefile")
        {
            return Json(HttpStatusCode.OK, Where(MovieFiles, x => x["movieId"]!.ToString() == q["movieId"]));
        }

        if (m == "PUT" && p == "movie/editor")
        {
            foreach (var id in body!["movieIds"]!.AsArray())
            {
                Movies.First(x => x!["id"]!.ToString() == id!.ToString())!["monitored"] = body["monitored"]!.GetValue<bool>();
            }

            return Json(HttpStatusCode.OK, new JsonArray());
        }

        return Common(m, p, body);
    }

    private HttpResponseMessage Sonarr(string m, string p, System.Collections.Specialized.NameValueCollection q, JsonNode? body)
    {
        if (m == "GET" && p == "series")
        {
            return Json(HttpStatusCode.OK, q["tvdbId"] is { } t ? Where(Series, x => x["tvdbId"]!.ToString() == t) : Where(Series, _ => true));
        }

        if (m == "GET" && p == "episodefile")
        {
            return Json(HttpStatusCode.OK, Where(EpisodeFiles, x => x["seriesId"]!.ToString() == q["seriesId"]));
        }

        if (m == "GET" && p == "episode")
        {
            return Json(HttpStatusCode.OK, Where(Episodes, x => x["seriesId"]!.ToString() == q["seriesId"]));
        }

        if (m == "PUT" && p == "episode/monitor")
        {
            foreach (var id in body!["episodeIds"]!.AsArray())
            {
                Episodes.First(x => x!["id"]!.ToString() == id!.ToString())!["monitored"] = body["monitored"]!.GetValue<bool>();
            }

            return Json(HttpStatusCode.OK, new JsonArray());
        }

        return Common(m, p, body);
    }

    private HttpResponseMessage Common(string m, string p, JsonNode? body)
    {
        if (m == "POST" && p == "command")
        {
            OnRescan?.Invoke(body!);
            return Json(HttpStatusCode.OK, new JsonObject { ["id"] = 900, ["name"] = body!["name"]!.GetValue<string>(), ["status"] = "queued" });
        }

        if (m == "GET" && p == "command/900")
        {
            return Json(HttpStatusCode.OK, new JsonObject { ["id"] = 900, ["status"] = "completed" });
        }

        return Json(HttpStatusCode.NotFound, new JsonObject());
    }
}

public sealed class Fixture
{
    public Fixture(FakeArr arr, bool releases = true, string? ltsRoot = "/lts", bool sonarrConfigured = true)
    {
        Arr = arr;
        var conns = new DelegateArrConnectionProvider(
            k => k == ArrServiceKind.Sonarr
                ? (sonarrConfigured ? new ArrConnection(FakeArr.SonarrUrl, "k") : new ArrConnection(null, null))
                : new ArrConnection(FakeArr.RadarrUrl, "k"),
            () => releases ? new ArrReleasesConnection(FakeArr.ReleasesUrl, "tok") : null);
        var mapper = new ArrPathMapper(() => new ArrPathMapOptions(), new ArrLtsGuard(() => ltsRoot));
        Options = new ArrArchiveOptions { PollInterval = TimeSpan.FromMilliseconds(1), RequestTimeout = TimeSpan.FromSeconds(5) };
        Client = new ArrArchiveClient(arr, conns, mapper, Options, NullLogger<ArrArchiveClient>.Instance);
    }

    public FakeArr Arr { get; }

    public ArrArchiveOptions Options { get; }

    public ArrArchiveClient Client { get; }
}
