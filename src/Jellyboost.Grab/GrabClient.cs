using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Grab;

/// <summary>The jellyboost-grab HTTP API, as far as Jellyboost uses it. Every call throws <see cref="GrabException"/> on failure.</summary>
public interface IGrabClient
{
    /// <summary>Gets a value indicating whether a URL is set (the token may still be missing or wrong).</summary>
    bool IsConfigured { get; }

    /// <summary>Lists titles (<c>GET /titles</c>).</summary>
    /// <param name="kind">movie or series; null for both.</param>
    /// <param name="tmdbId">Only the title with this TMDB id.</param>
    /// <param name="wanted">Only wanted (true) or unwanted (false) titles.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The title summaries.</returns>
    Task<IReadOnlyList<GrabTitleSummary>> GetTitlesAsync(string? kind, int? tmdbId, bool? wanted, CancellationToken ct);

    /// <summary>Gets a title with its episodes, seasons and active downloads (<c>GET /titles/{id}</c>).</summary>
    /// <param name="id">The title id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The title; null when jellyboost-grab does not know it.</returns>
    Task<GrabTitle?> GetTitleAsync(int id, CancellationToken ct);

    /// <summary>Creates or updates a title, marks it wanted and schedules a search now (<c>POST /titles</c>).</summary>
    /// <param name="kind">movie or series.</param>
    /// <param name="tmdbId">The TMDB id.</param>
    /// <param name="seasons">The seasons wanted (series); null for all.</param>
    /// <param name="requestedBy">Who asked.</param>
    /// <param name="follow">A series: whether it follows new episodes afterwards; null leaves grab's default (follow).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The title.</returns>
    Task<GrabTitle> RequestTitleAsync(string kind, int tmdbId, IReadOnlyList<int>? seasons, string? requestedBy, bool? follow, CancellationToken ct);

    /// <summary>Changes what is wanted (<c>PATCH /titles/{id}</c>).</summary>
    /// <param name="id">The title id.</param>
    /// <param name="patch">The change.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The title as it is now.</returns>
    Task<GrabTitle> PatchTitleAsync(int id, GrabPatch patch, CancellationToken ct);

    /// <summary>Searches a title now (<c>POST /titles/{id}/search</c>); the call returns when the search is over.</summary>
    /// <param name="titleId">The title id.</param>
    /// <param name="season">The season; null for the whole title.</param>
    /// <param name="episode">The episode.</param>
    /// <param name="download">Also start the pick.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The search.</returns>
    Task<GrabSearch> SearchAsync(int titleId, int? season, int? episode, bool download, CancellationToken ct);

    /// <summary>Lists the files of a title, current and replaced (<c>GET /titles/{id}/files</c>).</summary>
    /// <param name="titleId">The title id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The files.</returns>
    Task<IReadOnlyList<GrabFileSummary>> GetFilesAsync(int titleId, CancellationToken ct);

    /// <summary>Deletes a file and its sidecars from disk; the item becomes unwanted (<c>DELETE /files/{id}</c>).</summary>
    /// <param name="fileId">The file id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>False when jellyboost-grab does not know the file (already gone).</returns>
    Task<bool> DeleteFileAsync(int fileId, CancellationToken ct);

    /// <summary>Puts a replaced file back from the undo folder (<c>POST /files/{id}/restore</c>).</summary>
    /// <param name="fileId">The id of the replaced file.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>False when jellyboost-grab does not know the file or no longer has it.</returns>
    Task<bool> RestoreFileAsync(int fileId, CancellationToken ct);

    /// <summary>Has jellyboost-grab measure the files of a title again from disk (<c>POST /titles/{id}/rescan</c>).</summary>
    /// <param name="titleId">The title id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>False when jellyboost-grab does not know the title.</returns>
    Task<bool> RescanAsync(int titleId, CancellationToken ct);

    /// <summary>
    /// Asks for a better version of a title's files, of one season or one episode (<c>POST /titles/{id}/upgrade</c>): each item
    /// below tier 1 is searched at grab's next tick and replaced only by a release expected better (a season stays one release),
    /// else gets a missing dub or subtitles. Never a download of what is already there.
    /// </summary>
    /// <param name="titleId">The title id.</param>
    /// <param name="season">The season; null for the whole title.</param>
    /// <param name="episode">The episode (with a season).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of items asked; 0 when none is below tier 1.</returns>
    Task<int> RequestUpgradeAsync(int titleId, int? season, int? episode, CancellationToken ct);

    /// <summary>Withdraws the better version asked for a title (<c>DELETE /titles/{id}/upgrade</c>); what runs for it stops.</summary>
    /// <param name="titleId">The title id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>False when jellyboost-grab does not know the title.</returns>
    Task<bool> CancelUpgradeAsync(int titleId, CancellationToken ct);

    /// <summary>Looks up the files at Jellyfin paths (<c>POST /lookup</c>).</summary>
    /// <param name="paths">Library (STS) paths; an archive path is refused.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>One entry per path jellyboost-grab answers for.</returns>
    Task<IReadOnlyList<GrabLookupItem>> LookupAsync(IReadOnlyList<string> paths, CancellationToken ct);

    /// <summary>Lists downloads (<c>GET /downloads</c>).</summary>
    /// <param name="activeOnly">Only the downloads still going.</param>
    /// <param name="titleId">Only the downloads of this title.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The downloads.</returns>
    Task<IReadOnlyList<GrabDownload>> GetDownloadsAsync(bool activeOnly, int? titleId, CancellationToken ct);

    /// <summary>Removes a download (<c>DELETE /downloads/{id}</c>).</summary>
    /// <param name="id">The download id.</param>
    /// <param name="blocklist">Also blocklist the release.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>False when no such download exists.</returns>
    Task<bool> CancelDownloadAsync(int id, bool blocklist, CancellationToken ct);

    /// <summary>Asks the service how it is (<c>GET /health</c>, no token needed).</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The health.</returns>
    Task<GrabHealth> GetHealthAsync(CancellationToken ct);

    /// <summary>Passes a call of the dashboard to jellyboost-grab unchanged (<see cref="GrabForwarding"/> says which).</summary>
    /// <param name="method">The HTTP method.</param>
    /// <param name="pathAndQuery">grab's path and query string, without a leading slash.</param>
    /// <param name="body">The JSON body; null for none.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>grab's status and body, errors included; throws <see cref="GrabException"/> only when grab cannot be reached.</returns>
    Task<GrabForwarded> ForwardAsync(HttpMethod method, string pathAndQuery, string? body, CancellationToken ct);
}

/// <summary>What jellyboost-grab answered to a forwarded call.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Body">The JSON body as sent (may be empty).</param>
public sealed record GrabForwarded(int Status, string Body);

/// <summary>
/// The one client of jellyboost-grab: bearer token from <see cref="IGrabConnectionProvider"/>, every path through the
/// <see cref="GrabLtsGuard"/>, errors mapped to <see cref="GrabException"/>.
/// </summary>
public sealed class GrabClient : IGrabClient
{
    /// <summary>The name of the <see cref="HttpClient"/>.</summary>
    public const string HttpClientName = "jellyboost-grab";

    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(20);

    // a search reads indexers, torrent lists and NFOs before it answers
    private static readonly TimeSpan Slow = TimeSpan.FromMinutes(3);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString };

    private static readonly JsonSerializerOptions JsonOut = new(Json) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private readonly IHttpClientFactory _http;
    private readonly IGrabConnectionProvider _connection;
    private readonly GrabLtsGuard? _guard;
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="GrabClient"/> class.</summary>
    /// <param name="http">The HTTP client factory.</param>
    /// <param name="connection">The connection provider.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="guard">Refuses archive paths; null = no LTS configured.</param>
    public GrabClient(IHttpClientFactory http, IGrabConnectionProvider connection, ILogger<GrabClient> logger, GrabLtsGuard? guard = null)
    {
        _http = http;
        _connection = connection;
        _logger = logger;
        _guard = guard;
    }

    /// <inheritdoc />
    public bool IsConfigured
    {
        get
        {
            try
            {
                return _connection.Get() is not null;
            }
            catch (GrabException)
            {
                return false;
            }
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GrabTitleSummary>> GetTitlesAsync(string? kind, int? tmdbId, bool? wanted, CancellationToken ct)
    {
        var query = new List<string>();
        if (kind is not null)
        {
            query.Add("kind=" + Uri.EscapeDataString(kind));
        }

        if (tmdbId is not null)
        {
            query.Add("tmdb=" + Num(tmdbId.Value));
        }

        if (wanted is not null)
        {
            query.Add("wanted=" + (wanted.Value ? "1" : "0"));
        }

        return await ListAsync<GrabTitleSummary>(HttpMethod.Get, "titles" + Query(query), null, Quick, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<GrabTitle?> GetTitleAsync(int id, CancellationToken ct)
    {
        try
        {
            return await ReadAsync<GrabTitle>(HttpMethod.Get, "titles/" + Num(id), null, Quick, ct).ConfigureAwait(false);
        }
        catch (GrabException e) when (e.Failure == GrabFailure.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public Task<GrabTitle> RequestTitleAsync(string kind, int tmdbId, IReadOnlyList<int>? seasons, string? requestedBy, bool? follow, CancellationToken ct)
    {
        var body = new JsonObject { ["kind"] = kind, ["tmdbId"] = tmdbId };
        if (seasons is { Count: > 0 })
        {
            body["seasons"] = new JsonArray(seasons.Distinct().Order().Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        }

        if (!string.IsNullOrWhiteSpace(requestedBy))
        {
            body["requestedBy"] = requestedBy;
        }

        if (follow is not null && kind == "series")
        {
            body["follow"] = follow.Value;
        }

        return RequireAsync<GrabTitle>(HttpMethod.Post, "titles", body, Slow, ct);
    }

    /// <inheritdoc />
    public Task<GrabTitle> PatchTitleAsync(int id, GrabPatch patch, CancellationToken ct)
        => RequireAsync<GrabTitle>(HttpMethod.Patch, "titles/" + Num(id), JsonSerializer.SerializeToNode(patch, JsonOut), Quick, ct);

    /// <inheritdoc />
    public Task<GrabSearch> SearchAsync(int titleId, int? season, int? episode, bool download, CancellationToken ct)
    {
        var body = new JsonObject();
        if (season is not null)
        {
            body["season"] = season;
        }

        if (episode is not null)
        {
            body["episode"] = episode;
        }

        if (download)
        {
            body["download"] = true;
        }

        return RequireAsync<GrabSearch>(HttpMethod.Post, $"titles/{Num(titleId)}/search", body, Slow, ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<GrabFileSummary>> GetFilesAsync(int titleId, CancellationToken ct)
        => ListAsync<GrabFileSummary>(HttpMethod.Get, $"titles/{Num(titleId)}/files", null, Quick, ct);

    /// <inheritdoc />
    public Task<bool> DeleteFileAsync(int fileId, CancellationToken ct)
        => OkOrGoneAsync(HttpMethod.Delete, "files/" + Num(fileId), Quick, ct);

    /// <inheritdoc />
    public Task<bool> RestoreFileAsync(int fileId, CancellationToken ct)
        => OkOrGoneAsync(HttpMethod.Post, $"files/{Num(fileId)}/restore", Quick, ct);

    /// <inheritdoc />
    public Task<bool> RescanAsync(int titleId, CancellationToken ct)
        => OkOrGoneAsync(HttpMethod.Post, $"titles/{Num(titleId)}/rescan", Slow, ct);

    /// <inheritdoc />
    public async Task<int> RequestUpgradeAsync(int titleId, int? season, int? episode, CancellationToken ct)
    {
        var body = new JsonObject();
        if (season is not null)
        {
            body["season"] = season;
        }

        if (episode is not null)
        {
            body["episode"] = episode;
        }

        try
        {
            var node = await RequireAsync<JsonObject>(HttpMethod.Post, $"titles/{Num(titleId)}/upgrade", body, Quick, ct).ConfigureAwait(false);
            return node["items"]?.GetValue<int>() ?? 0;
        }
        catch (GrabException e) when (e.Failure == GrabFailure.Conflict)
        {
            return 0; // nothing below tier 1
        }
    }

    /// <inheritdoc />
    public Task<bool> CancelUpgradeAsync(int titleId, CancellationToken ct)
        => OkOrGoneAsync(HttpMethod.Delete, $"titles/{Num(titleId)}/upgrade", Quick, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<GrabLookupItem>> LookupAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        foreach (var path in paths)
        {
            _guard?.Ensure(path);
        }

        var body = new JsonObject { ["paths"] = new JsonArray(paths.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()) };
        return ListAsync<GrabLookupItem>(HttpMethod.Post, "lookup", body, Quick, ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<GrabDownload>> GetDownloadsAsync(bool activeOnly, int? titleId, CancellationToken ct)
    {
        var query = new List<string> { "state=" + (activeOnly ? "active" : "all") };
        if (titleId is not null)
        {
            query.Add("titleId=" + Num(titleId.Value));
        }

        return ListAsync<GrabDownload>(HttpMethod.Get, "downloads" + Query(query), null, Quick, ct);
    }

    /// <inheritdoc />
    public Task<bool> CancelDownloadAsync(int id, bool blocklist, CancellationToken ct)
        => OkOrGoneAsync(HttpMethod.Delete, $"downloads/{Num(id)}" + (blocklist ? "?blocklist=1" : string.Empty), Quick, ct);

    /// <inheritdoc />
    public Task<GrabHealth> GetHealthAsync(CancellationToken ct)
        => RequireAsync<GrabHealth>(HttpMethod.Get, "health", null, Quick, ct, authenticate: false);

    /// <inheritdoc />
    public async Task<GrabForwarded> ForwardAsync(HttpMethod method, string pathAndQuery, string? body, CancellationToken ct)
    {
        var connection = _connection.Get() ?? throw new GrabException(GrabFailure.NotConfigured, "jellyboost-grab is not configured.");
        using var request = new HttpRequestMessage(method, new Uri(connection.BaseUrl, pathAndQuery));
        if (connection.Token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
        }

        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrEmpty(body))
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(method == HttpMethod.Post ? Slow : Quick);  // a search answers when it is over
        try
        {
            using var http = _http.CreateClient(HttpClientName);
            using var response = await http.SendAsync(request, limit.Token).ConfigureAwait(false);
            return new GrabForwarded((int)response.StatusCode, await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
        }
        catch (HttpRequestException e)
        {
            _logger.LogInformation("jellyboost-grab {Method} {Path} failed: {Reason}", method, pathAndQuery.Split('?')[0], e.HttpRequestError);
            throw new GrabException(GrabFailure.Unreachable, "jellyboost-grab cannot be reached.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GrabException(GrabFailure.Unreachable, "jellyboost-grab did not answer in time.");
        }
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    private static string Query(List<string> query) => query.Count == 0 ? string.Empty : "?" + string.Join("&", query);

    private async Task<IReadOnlyList<T>> ListAsync<T>(HttpMethod method, string path, JsonNode? body, TimeSpan timeout, CancellationToken ct)
    {
        var node = await SendAsync(method, path, body, timeout, true, ct).ConfigureAwait(false);
        return node is JsonArray array ? array.Select(n => n.Deserialize<T>(Json)).OfType<T>().ToArray() : [];
    }

    private async Task<T?> ReadAsync<T>(HttpMethod method, string path, JsonNode? body, TimeSpan timeout, CancellationToken ct)
        where T : class
    {
        var node = await SendAsync(method, path, body, timeout, true, ct).ConfigureAwait(false);
        return node is JsonObject ? node.Deserialize<T>(Json) : null;
    }

    private async Task<T> RequireAsync<T>(HttpMethod method, string path, JsonNode? body, TimeSpan timeout, CancellationToken ct, bool authenticate = true)
        where T : class
    {
        var node = await SendAsync(method, path, body, timeout, authenticate, ct).ConfigureAwait(false);
        return (node is JsonObject ? node.Deserialize<T>(Json) : null)
            ?? throw new GrabException(GrabFailure.Unreachable, "jellyboost-grab answered with something unexpected.");
    }

    private async Task<bool> OkOrGoneAsync(HttpMethod method, string path, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await SendAsync(method, path, null, timeout, true, ct).ConfigureAwait(false);
            return true;
        }
        catch (GrabException e) when (e.Failure == GrabFailure.NotFound)
        {
            return false;
        }
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, TimeSpan timeout, bool authenticate, CancellationToken ct)
    {
        var connection = _connection.Get() ?? throw new GrabException(GrabFailure.NotConfigured, "jellyboost-grab is not configured.");
        using var request = new HttpRequestMessage(method, new Uri(connection.BaseUrl, path));
        if (authenticate && connection.Token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
        }

        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var route = path.Split('?')[0];
        try
        {
            using var http = _http.CreateClient(HttpClientName);
            using var response = await http.SendAsync(request, limit.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return ParseBody(text);
            }

            var detail = ErrorOf(text);
            _logger.LogInformation("jellyboost-grab {Method} {Path} answered {Status}: {Detail}", method, route, (int)response.StatusCode, detail);
            throw response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new GrabException(GrabFailure.Unauthorized, "jellyboost-grab rejected the access token."),
                HttpStatusCode.NotFound => new GrabException(GrabFailure.NotFound, detail ?? "jellyboost-grab does not know this."),
                HttpStatusCode.Conflict => new GrabException(GrabFailure.Conflict, detail ?? "jellyboost-grab cannot do that now."),
                HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge => new GrabException(GrabFailure.BadRequest, detail ?? "jellyboost-grab refused the request."),
                _ => new GrabException(GrabFailure.Unreachable, "jellyboost-grab failed" + (detail is null ? "." : ": " + detail)),
            };
        }
        catch (HttpRequestException e)
        {
            _logger.LogInformation("jellyboost-grab {Method} {Path} failed: {Reason}", method, route, e.HttpRequestError);
            throw new GrabException(GrabFailure.Unreachable, "jellyboost-grab cannot be reached.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GrabException(GrabFailure.Unreachable, "jellyboost-grab did not answer in time.");
        }
    }

    private static JsonNode? ParseBody(string text)
    {
        try
        {
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new GrabException(GrabFailure.Unreachable, "jellyboost-grab answered with something that is not JSON.");
        }
    }

    private static string? ErrorOf(string text)
    {
        try
        {
            var error = (JsonNode.Parse(text) as JsonObject)?["error"]?.GetValue<string>();
            return error is { Length: > 200 } ? error[..200] : error;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
