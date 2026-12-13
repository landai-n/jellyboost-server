using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyboost.Grab;

namespace Jellyboost.Grab.Tests;

/// <summary>
/// An in-memory jellyboost-grab behind one <see cref="HttpMessageHandler"/> (also the <see cref="IHttpClientFactory"/>): the routes of
/// the API table in nas/jellyboost-grab/BUILD.md section D, a bearer check and <c>{error}</c> bodies. Shared by the test projects.
/// </summary>
public sealed class FakeGrab : HttpMessageHandler, IHttpClientFactory
{
    public const string Token = "s3cret-token";

    public static readonly Uri Url = new("http://grab.test/");

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private readonly List<GrabRequest> _requests = [];

    public IReadOnlyList<GrabRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    public List<GrabTitle> Titles { get; } = [];

    /// <summary>Gets the files of each title, by title id.</summary>
    public Dictionary<int, List<GrabFileSummary>> Files { get; } = [];

    public List<GrabDownload> Downloads { get; } = [];

    /// <summary>Gets or sets a value indicating whether the service is unreachable.</summary>
    public bool Down { get; set; }

    /// <summary>Gets or sets the outcome of every search.</summary>
    public string SearchOutcome { get; set; } = "downloading";

    /// <summary>Gets or sets how many items <c>POST /titles/{id}/upgrade</c> asks; null: those of the title (season, episode) below tier 1.</summary>
    public int? UpgradeItems { get; set; }

    /// <summary>Gets or sets an answer for <c>POST /lookup</c> computed from the paths; by default the files are found by path.</summary>
    public Func<IReadOnlyList<string>, IEnumerable<GrabLookupItem>>? LookupFor { get; set; }

    /// <summary>Gets or sets the dashboard's (dub, subtitle) language lists that <c>GET /settings</c> answers; null: no such route.</summary>
    public (string Dubs, string Subs)? Ladder { get; set; }

    /// <summary>Gets or sets a callback run when a title is rescanned (the files come back).</summary>
    public Action<GrabTitle>? OnRescan { get; set; }

    public void Reset()
    {
        lock (_gate)
        {
            _requests.Clear();
        }
    }

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    /// <summary>Asks a better version for one item of <paramref name="title"/> (a movie: season and episode -1), as grab's schedule says.</summary>
    public static void Ask(GrabTitle title, int season, int episode)
    {
        title.Schedule.RemoveAll(s => s.Season == season && s.Episode == episode);
        title.Schedule.Add(new GrabScheduleItem { Season = season, Episode = episode, UpgradeRequestedAt = "2026-11-08T10:00:00+00:00" });
    }

    public GrabTitle AddMovie(int id, int tmdb, string name, bool wanted = true, string? path = null, int tier = 1, string language = "english")
    {
        var title = new GrabTitle { Id = id, Kind = "movie", TmdbId = tmdb, Name = name, Wanted = wanted, HasFile = path is not null, Available = true, OriginalLanguage = language, Tier = path is null ? null : tier };
        Titles.Add(title);
        Files[id] = path is null ? [] : [new GrabFileSummary { Id = id * 100, Path = path, Tier = tier, TierLabel = "T" + tier, State = "current", Size = 1000 }];
        return title;
    }

    /// <summary>Adds a series whose episodes are numbered from 1 in each season; <paramref name="withFiles"/> lists the (season, episode) that have a file.</summary>
    public GrabTitle AddSeries(int id, int tmdb, string name, int seasons, int perSeason, bool wanted = false, Func<int, int, string?>? pathOf = null, string language = "english")
    {
        var title = new GrabTitle { Id = id, Kind = "series", TmdbId = tmdb, Name = name, Wanted = wanted, Available = true, OriginalLanguage = language };
        var files = new List<GrabFileSummary>();
        for (var s = 1; s <= seasons; s++)
        {
            for (var e = 1; e <= perSeason; e++)
            {
                var epId = (id * 1000) + (s * 100) + e;
                var path = pathOf?.Invoke(s, e);
                GrabFileSummary? file = null;
                if (path is not null)
                {
                    file = new GrabFileSummary { Id = epId * 10, Path = path, Tier = 2, TierLabel = "T2", State = "current", EpisodeId = epId };
                    files.Add(file);
                }

                title.Episodes.Items.Add(new GrabEpisode { Id = epId, Season = s, Episode = e, Name = $"E{e}", AirDate = "2020-01-01", Wanted = wanted, File = file });
            }
        }

        Titles.Add(title);
        Files[id] = files;
        Refresh(title);
        return title;
    }

    /// <summary>Recomputes the counts, seasons and flags of a title from its episodes.</summary>
    public void Refresh(GrabTitle title)
    {
        var items = title.Episodes.Items;
        if (items.Count == 0)
        {
            return;
        }

        title.Episodes.Counts = new GrabEpisodeCounts { Total = items.Count, Aired = items.Count, OnDisk = items.Count(e => e.File is not null), Wanted = items.Count(e => e.Wanted) };
        title.HasFile = title.Episodes.Counts.OnDisk > 0;
        title.Seasons = items.GroupBy(e => e.Season).OrderBy(g => g.Key)
            .Select(g => new GrabSeason { Season = g.Key, Wanted = g.Any(e => e.Wanted), Episodes = g.Count(), Aired = g.Count(), OnDisk = g.Count(e => e.File is not null) }).ToList();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // a real handler gives up on a cancelled request; .NET 10 no longer does it for us when reading buffered content
        cancellationToken.ThrowIfCancellationRequested();
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new GrabRequest(request.Method.Method, request.RequestUri!.AbsolutePath, request.RequestUri.Query.TrimStart('?'), request.Headers.Authorization?.ToString(), body);
        lock (_gate)
        {
            _requests.Add(recorded);
        }

        if (Down)
        {
            throw new HttpRequestException("down");
        }

        if (recorded.Path != "/health" && recorded.Auth != "Bearer " + Token)
        {
            return Reply(HttpStatusCode.Unauthorized, new JsonObject { ["error"] = "unauthorized" });
        }

        lock (_gate)
        {
            return Route(recorded);
        }
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, JsonNode? json)
        => new(status) { Content = new StringContent(json?.ToJsonString() ?? string.Empty, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Json<T>(T value, HttpStatusCode status = HttpStatusCode.OK) => Reply(status, JsonSerializer.SerializeToNode(value, Web));

    private static HttpResponseMessage NotFound() => Reply(HttpStatusCode.NotFound, new JsonObject { ["error"] = "not found" });

    private static Dictionary<string, string> QueryOf(string query)
        => query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : string.Empty);

    private HttpResponseMessage Route(GrabRequest r)
    {
        var parts = r.Path.Trim('/').Split('/');
        var query = QueryOf(r.Query);
        var json = r.Json;
        int? Id(int i) => parts.Length > i && int.TryParse(parts[i], out var n) ? n : null;
        GrabTitle? Title(int i) => Titles.FirstOrDefault(t => t.Id == Id(i));

        switch (r.Method, parts)
        {
            case ("GET", ["health"]):
                return Json(new GrabHealth { Ok = true, Titles = Titles.Count, Files = Files.Values.Sum(f => f.Count), DownloadsActive = Downloads.Count(d => d.IsActive) });
            case ("GET", ["titles"]):
                return Json(Titles.Where(t => (!query.ContainsKey("kind") || t.Kind == query["kind"]) && (!query.ContainsKey("tmdb") || t.TmdbId.ToString(CultureInfo.InvariantCulture) == query["tmdb"]) && (!query.ContainsKey("wanted") || t.Wanted == (query["wanted"] == "1")))
                    .Select(Summary).ToList());
            case ("POST", ["titles"]):
                return RequestTitle(json!);
            case ("GET", ["titles", _]):
                return Title(1) is { } t1 ? Json(t1) : NotFound();
            case ("PATCH", ["titles", _]):
                return Title(1) is { } t2 ? Patch(t2, json!) : NotFound();
            case ("POST", ["titles", _, "search"]):
                return Title(1) is { } t3 ? Json(new GrabSearch { Id = 77, TitleId = t3.Id, Season = json?["season"]?.GetValue<int>(), Episode = json?["episode"]?.GetValue<int>(), Outcome = SearchOutcome, Reason = "manual" }) : NotFound();
            case ("GET", ["titles", _, "files"]):
                return Title(1) is { } t4 ? Json(Files.GetValueOrDefault(t4.Id) ?? []) : NotFound();
            case ("POST", ["titles", _, "rescan"]):
                if (Title(1) is not { } t5)
                {
                    return NotFound();
                }

                OnRescan?.Invoke(t5);
                return Reply(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
            case ("GET", ["settings"]) when Ladder is { } ladder:
                return Reply(HttpStatusCode.OK, new JsonObject
                {
                    ["settings"] = new JsonArray(
                        new JsonObject { ["key"] = "dubLanguages", ["group"] = "languages", ["type"] = "text", ["value"] = ladder.Dubs },
                        new JsonObject { ["key"] = "subLanguages", ["group"] = "languages", ["type"] = "text", ["value"] = ladder.Subs },
                        new JsonObject { ["key"] = "maxDownloads", ["group"] = "downloads", ["type"] = "int", ["value"] = 3 }),
                });
            case ("POST", ["titles", _, "upgrade"]):
                if (Title(1) is not { } t7)
                {
                    return NotFound();
                }

                var season = json?["season"]?.GetValue<int>();
                var episode = json?["episode"]?.GetValue<int>();
                // the items below tier 1, as grab's schedule keys them (a movie: -1, -1)
                var items = t7.Kind == "movie"
                    ? Files.GetValueOrDefault(t7.Id, []).Where(f => f.State == "current" && f.Tier > 1).Select(_ => (Season: -1, Episode: -1)).ToList()
                    : t7.Episodes.Items.Where(e => e.File is { Tier: > 1 } && (season is null || e.Season == season) && (episode is null || e.Episode == episode)).Select(e => (e.Season, e.Episode)).ToList();
                var asked = UpgradeItems ?? items.Count;
                if (asked == 0)
                {
                    return Reply(HttpStatusCode.Conflict, new JsonObject { ["error"] = "nothing below tier 1" });
                }

                t7.UpgradeRequested += asked;
                items.ForEach(i => Ask(t7, i.Season, i.Episode));

                return Reply(HttpStatusCode.OK, new JsonObject { ["items"] = asked });
            case ("DELETE", ["titles", _, "upgrade"]):
                if (Title(1) is not { } t6)
                {
                    return NotFound();
                }

                t6.UpgradeRequested = 0;
                t6.Schedule.ForEach(s => s.UpgradeRequestedAt = null);
                return Reply(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
            case ("POST", ["lookup"]):
                return Lookup(json!);
            case ("DELETE", ["files", _]):
                return FileAction(Id(1), "deleted", keepCurrent: false);
            case ("POST", ["files", _, "restore"]):
                return FileAction(Id(1), "current", keepCurrent: true);
            case ("GET", ["downloads"]):
                return Json(Downloads.Where(d => (!query.TryGetValue("state", out var s) || s != "active" || d.IsActive) && (!query.ContainsKey("titleId") || d.TitleId.ToString(CultureInfo.InvariantCulture) == query["titleId"])).ToList());
            case ("DELETE", ["downloads", _]):
                var gone = Downloads.RemoveAll(d => d.Id == Id(1));
                return gone == 0 ? NotFound() : Reply(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
            default:
                return NotFound();
        }
    }

    private static GrabTitleSummary Summary(GrabTitle t) => new()
    {
        Id = t.Id, Kind = t.Kind, TmdbId = t.TmdbId, ImdbId = t.ImdbId, Name = t.Name, Year = t.Year, OriginalLanguage = t.OriginalLanguage, Status = t.Status,
        ReleaseDate = t.ReleaseDate, Available = t.Available, Wanted = t.Wanted, Source = t.Source, HasFile = t.HasFile, Tier = t.Tier, TierLabel = t.TierLabel,
        Episodes = new GrabEpisodes { Counts = t.Episodes.Counts }, Searching = t.Searching, Downloading = t.Downloading,
    };

    private HttpResponseMessage RequestTitle(JsonNode body)
    {
        var kind = body["kind"]!.GetValue<string>();
        var tmdb = body["tmdbId"]!.GetValue<int>();
        var title = Titles.FirstOrDefault(t => t.Kind == kind && t.TmdbId == tmdb);
        if (title is null)
        {
            title = new GrabTitle { Id = 500 + Titles.Count, Kind = kind, TmdbId = tmdb, Name = "Requested", Source = "request", Available = true };
            Titles.Add(title);
            Files[title.Id] = [];
        }

        title.Wanted = true;
        title.Searching = true;
        var seasons = (body["seasons"] as JsonArray)?.Select(s => s!.GetValue<int>()).ToHashSet();
        foreach (var e in title.Episodes.Items)
        {
            e.Wanted = seasons is null || seasons.Contains(e.Season);
        }

        Refresh(title);
        return Json(title, HttpStatusCode.OK);
    }

    private HttpResponseMessage Patch(GrabTitle title, JsonNode body)
    {
        if (body["wanted"] is { } wanted)
        {
            title.Wanted = wanted.GetValue<bool>();
        }

        foreach (var (key, value) in (body["episodes"] as JsonObject) ?? [])
        {
            if (title.Episodes.Items.FirstOrDefault(e => e.Id.ToString(CultureInfo.InvariantCulture) == key) is { } e)
            {
                e.Wanted = value!.GetValue<bool>();
            }
        }

        foreach (var (key, value) in (body["seasons"] as JsonObject) ?? [])
        {
            foreach (var e in title.Episodes.Items.Where(e => e.Season.ToString(CultureInfo.InvariantCulture) == key))
            {
                e.Wanted = value!.GetValue<bool>();
            }
        }

        Refresh(title);
        return Json(title);
    }

    private HttpResponseMessage Lookup(JsonNode body)
    {
        var paths = body["paths"]!.AsArray().Select(p => p!.GetValue<string>()).ToList();
        if (LookupFor is not null)
        {
            return Json(LookupFor(paths).ToList());
        }

        var found = new List<GrabLookupItem>();
        foreach (var path in paths)
        {
            foreach (var (titleId, files) in Files)
            {
                if (files.FirstOrDefault(f => f.State == "current" && f.Path == path) is { } file)
                {
                    var episode = Titles.First(t => t.Id == titleId).Episodes.Items.FirstOrDefault(e => e.File?.Id == file.Id);
                    found.Add(new GrabLookupItem { Path = path, TitleId = titleId, EpisodeId = episode?.Id, FileId = file.Id, Tier = file.Tier, TierLabel = file.TierLabel });
                }
            }
        }

        return Json(found);
    }

    private HttpResponseMessage FileAction(int? id, string state, bool keepCurrent)
    {
        foreach (var (titleId, files) in Files)
        {
            if (files.FirstOrDefault(f => f.Id == id) is not { } file)
            {
                continue;
            }

            if (keepCurrent)
            {
                // the file that stood in its place is the one that was replaced
                foreach (var other in files.Where(f => f.State == "current" && f.EpisodeId == file.EpisodeId && f.Id != file.Id))
                {
                    other.State = "replaced";
                }
            }

            file.State = state;
            var title = Titles.First(t => t.Id == titleId);
            foreach (var e in title.Episodes.Items.Where(e => e.File?.Id == file.Id))
            {
                e.File = state == "current" ? file : null;
            }

            Refresh(title);
            return Reply(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
        }

        return NotFound();
    }
}
