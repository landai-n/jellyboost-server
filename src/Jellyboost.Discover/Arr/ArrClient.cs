using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Jellyboost.Discover.Clients;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Arr;

public enum ArrKind
{
    Radarr,
    Sonarr,
}

public class ArrInstanceOptions
{
    public string Url { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public int QualityProfileId { get; set; }
    public string RootFolder { get; set; } = string.Empty;
    /// <summary>Radarr only: announced, inCinemas or released.</summary>
    public string MinimumAvailability { get; set; } = "released";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>Thin Radarr or Sonarr API v3 client (X-Api-Key).</summary>
public class ArrClient : ApiClient
{
    public const string HttpClientName = "Discover.Arr";

    private readonly Func<ArrInstanceOptions> _options;

    public ArrClient(ArrKind kind, IHttpClientFactory httpFactory, Func<ArrInstanceOptions> options, ILogger logger)
        : base(httpFactory, HttpClientName, logger)
    {
        Kind = kind;
        _options = options;
    }

    public ArrKind Kind { get; }

    public ArrInstanceOptions Options => _options();

    protected override string ServiceName => Kind.ToString();

    protected override HttpRequestMessage Build(HttpMethod method, string pathAndQuery)
    {
        var o = _options();
        if (!o.IsConfigured)
        {
            throw NotConfigured(Kind + " URL and API key");
        }

        var req = new HttpRequestMessage(method, o.Url.TrimEnd('/') + "/api/v3/" + pathAndQuery.TrimStart('/'));
        req.Headers.Add("X-Api-Key", o.ApiKey.Trim());
        return req;
    }

    private HttpRequestMessage Json(HttpMethod method, string path, JsonNode body)
    {
        var req = Build(method, path);
        req.Content = JsonContent.Create(body);
        return req;
    }

    // ---- reading ----------------------------------------------------------------------------

    public Task<List<RadarrMovie>> GetMoviesAsync(CancellationToken ct) => SendAsync<List<RadarrMovie>>(Build(HttpMethod.Get, "movie"), ct);

    public Task<List<SonarrSeries>> GetSeriesAsync(CancellationToken ct) => SendAsync<List<SonarrSeries>>(Build(HttpMethod.Get, "series"), ct);

    /// <summary>Everything in the download queue (one page is plenty for a home server).</summary>
    public async Task<List<ArrQueueItem>> GetQueueAsync(CancellationToken ct)
    {
        var extra = Kind == ArrKind.Sonarr ? "&includeEpisode=true" : string.Empty;
        var page = await SendAsync<ArrQueuePage>(Build(HttpMethod.Get, "queue?page=1&pageSize=1000" + extra), ct).ConfigureAwait(false);
        return page?.Records ?? new();
    }

    /// <summary>Commands queued, running or recently finished (Radarr/Sonarr keep them a few minutes).</summary>
    public async Task<List<ArrCommand>> GetCommandsAsync(CancellationToken ct)
        => await SendAsync<List<ArrCommand>>(Build(HttpMethod.Get, "command"), ct).ConfigureAwait(false) ?? new();

    public async Task<JellyboostDiscoverArrOptions> GetOptionsAsync(CancellationToken ct)
    {
        var profiles = SendAsync<List<JellyboostDiscoverArrQualityProfile>>(Build(HttpMethod.Get, "qualityprofile"), ct);
        var folders = SendAsync<List<ArrRootFolder>>(Build(HttpMethod.Get, "rootfolder"), ct);
        await Task.WhenAll(profiles, folders).ConfigureAwait(false);
        var profileList = await profiles.ConfigureAwait(false);
        var folderList = await folders.ConfigureAwait(false);
        return new JellyboostDiscoverArrOptions
        {
            Profiles = profileList ?? new(),
            RootFolders = folderList?.Select(f => f.Path).ToList() ?? new(),
        };
    }

    public Task<ArrSystemStatus> TestAsync(CancellationToken ct) => SendAsync<ArrSystemStatus>(Build(HttpMethod.Get, "system/status"), ct);

    // ---- writing (full resources go back as they came, so unknown fields survive) -------------

    /// <summary>GET /movie?tmdbId= or /series?tvdbId=: the existing entry, or null.</summary>
    public async Task<JsonObject?> FindAsync(int id, CancellationToken ct)
    {
        var path = Kind == ArrKind.Radarr ? $"movie?tmdbId={id}" : $"series?tvdbId={id}";
        var list = await SendAsync<JsonArray>(Build(HttpMethod.Get, path), ct).ConfigureAwait(false);
        return list?.OfType<JsonObject>().FirstOrDefault();
    }

    /// <summary>What Radarr/Sonarr know about a title they do not have yet (the body to add it with).</summary>
    public async Task<JsonObject> LookupAsync(int id, CancellationToken ct)
    {
        if (Kind == ArrKind.Radarr)
        {
            return await SendAsync<JsonObject>(Build(HttpMethod.Get, $"movie/lookup/tmdb?tmdbId={id}"), ct).ConfigureAwait(false)
                ?? throw new ServiceException(HttpStatusCode.NotFound, "Radarr does not know this movie.");
        }

        var list = await SendAsync<JsonArray>(Build(HttpMethod.Get, $"series/lookup?term=tvdb:{id}"), ct).ConfigureAwait(false);
        return list?.OfType<JsonObject>().FirstOrDefault()
            ?? throw new ServiceException(HttpStatusCode.NotFound, "Sonarr does not know this series.");
    }

    public Task<JsonObject> AddAsync(JsonObject resource, CancellationToken ct)
        => SendAsync<JsonObject>(Json(HttpMethod.Post, Kind == ArrKind.Radarr ? "movie" : "series", resource), ct);

    public Task<JsonObject> UpdateAsync(int arrId, JsonObject resource, CancellationToken ct)
        => SendAsync<JsonObject>(Json(HttpMethod.Put, (Kind == ArrKind.Radarr ? "movie/" : "series/") + arrId, resource), ct);

    /// <summary>POST /command, e.g. MoviesSearch or SeasonSearch.</summary>
    public Task CommandAsync(JsonObject command, CancellationToken ct) => SendAsync(Json(HttpMethod.Post, "command", command), ct);
}
