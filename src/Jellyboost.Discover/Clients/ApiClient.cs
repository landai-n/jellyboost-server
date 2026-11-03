using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Clients;

/// <summary>An upstream service (TMDB, Radarr, Sonarr) failed in a way the user should see.</summary>
public class ServiceException : Exception
{
    public ServiceException(HttpStatusCode status, string message) : base(message)
    {
        Status = status;
    }

    public HttpStatusCode Status { get; }
}

/// <summary>Shared plumbing of the JSON API clients: building requests, sending them, readable errors.</summary>
public abstract class ApiClient
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly string _httpClientName;

    protected ApiClient(IHttpClientFactory httpFactory, string httpClientName, ILogger logger)
    {
        _httpFactory = httpFactory;
        _httpClientName = httpClientName;
        Logger = logger;
    }

    protected ILogger Logger { get; }

    /// <summary>"Radarr", "TMDB"... for messages.</summary>
    protected abstract string ServiceName { get; }

    /// <summary>Request for a path relative to the API root, authenticated; throws 503 when not configured.</summary>
    protected abstract HttpRequestMessage Build(HttpMethod method, string pathAndQuery);

    /// <summary>
    /// TMDB chokes on some characters that encodeURIComponent leaves alone, so escape those as well.
    /// </summary>
    public static string Escape(string value)
    {
        var sb = new StringBuilder(Uri.EscapeDataString(value));
        sb.Replace("!", "%21").Replace("'", "%27").Replace("(", "%28").Replace(")", "%29").Replace("*", "%2A");
        return sb.ToString();
    }

    public static string QueryString(IEnumerable<KeyValuePair<string, string>> query)
        => string.Join("&", query.Select(kv => kv.Key + "=" + Escape(kv.Value)));

    protected ServiceException NotConfigured(string what)
        => new(HttpStatusCode.ServiceUnavailable, $"Discover is not configured: set the {what} in Dashboard > Jellyboost > Discover.");

    protected async Task<T> SendAsync<T>(HttpRequestMessage req, CancellationToken ct)
    {
        using var res = await SendRawAsync(req, ct).ConfigureAwait(false);
        return (await res.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false))!;
    }

    protected async Task SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using var res = await SendRawAsync(req, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var http = _httpFactory.CreateClient(_httpClientName);
        HttpResponseMessage res;
        try
        {
            res = await http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Logger.LogWarning("{Service} unreachable ({Method} {Url}): {Message}", ServiceName, req.Method, req.RequestUri?.AbsolutePath, e.Message);
            throw new ServiceException(HttpStatusCode.BadGateway, ServiceName + " is unreachable.");
        }

        if (res.IsSuccessStatusCode)
        {
            return res;
        }

        using (res)
        {
            var message = ErrorMessage(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            Logger.LogDebug("{Service} {Method} {Url} -> {Status} {Message}", ServiceName, req.Method, req.RequestUri?.AbsolutePath, (int)res.StatusCode, message);
            throw new ServiceException(res.StatusCode, string.IsNullOrWhiteSpace(message)
                ? $"{ServiceName} returned HTTP {(int)res.StatusCode}."
                : $"{ServiceName}: {message}");
        }
    }

    /// <summary>
    /// The readable part of an error body: TMDB's status_message, an *arr "message", or the
    /// errorMessage of each *arr validation failure.
    /// </summary>
    internal static string? ErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var parts = root.EnumerateArray()
                    .Select(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("errorMessage", out var m) ? m.GetString() : null)
                    .OfType<string>()
                    .Distinct()
                    .ToList();
                return parts.Count > 0 ? string.Join(" ", parts) : null;
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "status_message", "message", "error" })
                {
                    if (root.TryGetProperty(name, out var m) && m.ValueKind == JsonValueKind.String)
                    {
                        return m.GetString();
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }
}
