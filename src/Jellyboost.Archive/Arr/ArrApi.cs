using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive.Arr;

/// <summary>Failure talking to an arr or arr-releases.</summary>
internal sealed class ArrException : Exception
{
    public ArrException(ArrSkipReason reason, string message)
        : base(message)
    {
        Reason = reason;
    }

    public ArrSkipReason Reason { get; }
}

/// <summary>Thin JSON HTTP layer over IHttpClientFactory (X-Api-Key / bearer, per-request timeout, cancellation).</summary>
internal sealed class ArrApi
{
    private readonly IHttpClientFactory _http;
    private readonly IArrConnectionProvider _connections;
    private readonly ArrArchiveOptions _options;
    private readonly ILogger _logger;

    public ArrApi(IHttpClientFactory http, IArrConnectionProvider connections, ArrArchiveOptions options, ILogger logger)
    {
        _http = http;
        _connections = connections;
        _options = options;
        _logger = logger;
    }

    public Task<JsonNode?> GetAsync(ArrServiceKind kind, string path, CancellationToken ct) => SendArrAsync(kind, HttpMethod.Get, path, null, ct);

    public Task<JsonNode?> PutAsync(ArrServiceKind kind, string path, JsonNode body, CancellationToken ct) => SendArrAsync(kind, HttpMethod.Put, path, body, ct);

    public Task<JsonNode?> PostAsync(ArrServiceKind kind, string path, JsonNode body, CancellationToken ct) => SendArrAsync(kind, HttpMethod.Post, path, body, ct);

    /// <summary>Deletes a record. A record that is already gone (404) counts as deleted.</summary>
    public async Task DeleteAsync(ArrServiceKind kind, string path, CancellationToken ct)
    {
        try
        {
            await SendArrAsync(kind, HttpMethod.Delete, path, null, ct).ConfigureAwait(false);
        }
        catch (ArrException e) when (e.Reason == ArrSkipReason.HttpError && e.Message.EndsWith("HTTP 404.", StringComparison.Ordinal))
        {
        }
    }

    public async Task<JsonNode?> PostReleasesAsync(ArrReleasesConnection c, string path, JsonNode body, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, c.Url!.TrimEnd('/') + "/" + path.TrimStart('/'));
        if (!string.IsNullOrWhiteSpace(c.Token))
        {
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + c.Token.Trim());
        }

        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await SendAsync("arr-releases", req, ct).ConfigureAwait(false);
    }

    private async Task<JsonNode?> SendArrAsync(ArrServiceKind kind, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        var c = _connections.GetConnection(kind);
        if (!c.IsConfigured)
        {
            throw new ArrException(ArrSkipReason.Unconfigured, kind + " URL and API key are not configured.");
        }

        var req = new HttpRequestMessage(method, c.Url!.TrimEnd('/') + "/api/v3/" + path.TrimStart('/'));
        req.Headers.Add("X-Api-Key", c.ApiKey!.Trim());
        if (body is not null)
        {
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        return await SendAsync(kind.ToString(), req, ct).ConfigureAwait(false);
    }

    private async Task<JsonNode?> SendAsync(string service, HttpRequestMessage req, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.RequestTimeout);
        try
        {
            using var http = _http.CreateClient(ArrArchiveOptions.HttpClientName);
            using var res = await http.SendAsync(req, timeout.Token).ConfigureAwait(false);
            var text = await res.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                _logger.LogDebug("{Service} {Method} {Path} -> {Status}", service, req.Method, req.RequestUri?.AbsolutePath, (int)res.StatusCode);
                var code = res.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                    ? ArrSkipReason.Unreachable
                    : ArrSkipReason.HttpError;
                throw new ArrException(code, $"{service} returned HTTP {(int)res.StatusCode}.");
            }

            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("{Service} unreachable ({Method} {Path}): {Message}", service, req.Method, req.RequestUri?.AbsolutePath, e.Message);
            throw new ArrException(ArrSkipReason.Unreachable, service + " is unreachable.");
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new ArrException(ArrSkipReason.HttpError, service + " returned invalid JSON: " + e.Message);
        }
    }
}
