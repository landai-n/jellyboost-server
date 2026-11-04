using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Releases;

/// <summary>The arr-releases HTTP API (<c>service/arr_releases/api.py</c>), as far as Jellyboost uses it.</summary>
public interface IReleasesClient
{
    /// <summary>Looks up the files at Jellyfin paths (POST /lookup).</summary>
    /// <param name="paths">Library (STS) paths; never an archive path.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The items arr-releases knows at these paths.</returns>
    Task<IReadOnlyList<ReleasesItem>> LookupAsync(IReadOnlyList<string> paths, CancellationToken ct);

    /// <summary>Starts a walk for the files at Jellyfin paths (POST /walks). One path always walks, several walk those not at the best tier.</summary>
    /// <param name="paths">Library (STS) paths; never an archive path.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The walks, new or already running.</returns>
    Task<IReadOnlyList<ReleasesWalkTicket>> StartWalksAsync(IReadOnlyList<string> paths, CancellationToken ct);

    /// <summary>Cancels a walk (DELETE /walks/{id}); the current file is kept.</summary>
    /// <param name="walkId">The walk id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>False when no active walk has this id.</returns>
    Task<bool> CancelWalkAsync(int walkId, CancellationToken ct);

    /// <summary>
    /// "Out of sync": puts back what the subtitle / dub steps added to the files at Jellyfin paths (POST /revert): deletes the added
    /// subtitle file, or puts the file from before the merge back. arr-releases also blocks that subtitle or release for the title.
    /// </summary>
    /// <param name="paths">Library (STS) paths.</param>
    /// <param name="kind">subs or dub; null for both.</param>
    /// <param name="user">Who reported it (kept with the case, to tune the checks).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>What was put back; empty when nothing was added to these files.</returns>
    Task<IReadOnlyList<ReleasesRevert>> RevertAsync(IReadOnlyList<string> paths, string? kind, string? user, CancellationToken ct);

    /// <summary>Asks arr-releases to read Radarr and Sonarr again (POST /rescan), so it learns files the arrs imported since. Best effort: failures are ignored.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True when arr-releases queued the rescan.</returns>
    Task<bool> RescanAsync(CancellationToken ct);
}

/// <summary>Typed client of arr-releases: bearer token from <see cref="IReleasesConnectionProvider"/>, errors mapped to <see cref="ReleasesException"/>.</summary>
public sealed class ReleasesClient : IReleasesClient
{
    /// <summary>The name of the <see cref="HttpClient"/>.</summary>
    public const string HttpClientName = "jellyboost-releases";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _http;
    private readonly IReleasesConnectionProvider _connection;
    private readonly ILogger<ReleasesClient> _logger;

    /// <summary>Initializes a new instance of the <see cref="ReleasesClient"/> class.</summary>
    /// <param name="http">The HTTP client factory.</param>
    /// <param name="connection">The connection provider.</param>
    /// <param name="logger">The logger.</param>
    public ReleasesClient(IHttpClientFactory http, IReleasesConnectionProvider connection, ILogger<ReleasesClient> logger)
    {
        _http = http;
        _connection = connection;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReleasesItem>> LookupAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var body = await SendAsync(HttpMethod.Post, "lookup", PathsBody(paths), ct).ConfigureAwait(false);
        return Read<ReleasesItem>(body, "items");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReleasesWalkTicket>> StartWalksAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var body = await SendAsync(HttpMethod.Post, "walks", PathsBody(paths), ct).ConfigureAwait(false);
        return Read<ReleasesWalkTicket>(body, "walks");
    }

    /// <inheritdoc />
    public async Task<bool> CancelWalkAsync(int walkId, CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, "walks/" + walkId.ToString(System.Globalization.CultureInfo.InvariantCulture), null, ct).ConfigureAwait(false);
            return true;
        }
        catch (ReleasesException e) when (e.Failure == ReleasesFailure.NotFound)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReleasesRevert>> RevertAsync(IReadOnlyList<string> paths, string? kind, string? user, CancellationToken ct)
    {
        var body = PathsBody(paths);
        body["reason"] = "out of sync";
        if (kind is not null)
        {
            body["kind"] = kind;
        }

        if (user is not null)
        {
            body["user"] = user;
        }

        try
        {
            return Read<ReleasesRevert>(await SendAsync(HttpMethod.Post, "revert", body, ct).ConfigureAwait(false), "reverted");
        }
        catch (ReleasesException e) when (e.Failure == ReleasesFailure.NotFound)
        {
            return [];
        }
    }

    /// <inheritdoc />
    public async Task<bool> RescanAsync(CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Post, "rescan", new JsonObject(), ct).ConfigureAwait(false);
            return true;
        }
        catch (ReleasesException)
        {
            return false;
        }
    }

    private static JsonObject PathsBody(IReadOnlyList<string> paths)
        => new() { ["paths"] = new JsonArray(paths.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()) };

    private static IReadOnlyList<T> Read<T>(JsonNode? body, string property)
        => body?[property] is JsonArray array ? array.Select(n => n.Deserialize<T>(Json)).OfType<T>().ToArray() : [];

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        var connection = _connection.Get() ?? throw new ReleasesException(ReleasesFailure.NotConfigured, "arr-releases is not configured.");
        using var request = new HttpRequestMessage(method, new Uri(connection.BaseUrl, path));
        if (connection.Token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
        }

        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        try
        {
            using var http = _http.CreateClient(HttpClientName);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return ParseBody(text);
            }

            var detail = ErrorOf(text);
            _logger.LogInformation("arr-releases {Method} {Path} answered {Status}: {Detail}", method, path, (int)response.StatusCode, detail);
            throw response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new ReleasesException(ReleasesFailure.Unauthorized, "arr-releases rejected the access token."),
                HttpStatusCode.NotFound => new ReleasesException(ReleasesFailure.NotFound, detail ?? "arr-releases does not know this item."),
                HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge => new ReleasesException(ReleasesFailure.BadRequest, detail ?? "arr-releases refused the request."),
                _ => new ReleasesException(ReleasesFailure.Unreachable, "arr-releases failed" + (detail is null ? "." : ": " + detail)),
            };
        }
        catch (HttpRequestException e)
        {
            _logger.LogInformation("arr-releases {Method} {Path} failed: {Reason}", method, path, e.HttpRequestError);
            throw new ReleasesException(ReleasesFailure.Unreachable, "arr-releases cannot be reached.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ReleasesException(ReleasesFailure.Unreachable, "arr-releases did not answer in time.");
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
            throw new ReleasesException(ReleasesFailure.Unreachable, "arr-releases answered with something that is not JSON.");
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
