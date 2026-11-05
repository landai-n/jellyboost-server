using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Services;

/// <summary>What a service writes in <c>&lt;name&gt;/service.json</c>.</summary>
public sealed class ServiceAnnouncement
{
    /// <summary>Gets or sets the name, which is also the name of its folder.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the base URL of the service, as Jellyfin reaches it.</summary>
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the token, used both ways.</summary>
    [JsonPropertyName("token")]
    public string Token { get; set; } = string.Empty;

    /// <summary>Gets or sets the version of the service.</summary>
    [JsonPropertyName("version")]
    public string? Version { get; set; }
}

/// <summary>A service found in the shared folder. The token is kept out of <see cref="ToString"/>.</summary>
/// <param name="Name">The name.</param>
/// <param name="Url">Its base URL (ends with a slash).</param>
/// <param name="Token">Its token.</param>
/// <param name="Version">Its version.</param>
/// <param name="LastSeen">When its <c>service.json</c> was last read.</param>
public sealed record RegisteredService(string Name, Uri Url, string Token, string? Version, DateTimeOffset LastSeen)
{
    /// <inheritdoc />
    public override string ToString() => $"{Name} {Url} {Version}";
}

/// <summary>Why a service call was refused.</summary>
public enum ServiceAuth
{
    /// <summary>The token is the one in the service's current <c>service.json</c>.</summary>
    Ok,

    /// <summary>No such service.</summary>
    UnknownService,

    /// <summary>A token is missing or is not the service's.</summary>
    BadToken,
}

/// <summary>The services that announced themselves.</summary>
public interface IServiceRegistry
{
    /// <summary>Gets the URL and token of a service.</summary>
    /// <param name="name">The name of the service.</param>
    /// <param name="url">Its base URL.</param>
    /// <param name="token">Its bearer token.</param>
    /// <returns>False when the service has not announced itself.</returns>
    bool TryGet(string name, out Uri url, out string token);

    /// <summary>Lists the services found.</summary>
    /// <returns>The services.</returns>
    IReadOnlyList<RegisteredService> List();

    /// <summary>Checks the token a service calls Jellyboost with against the one it announced (constant time).</summary>
    /// <param name="name">The name the service gave.</param>
    /// <param name="token">The token it gave.</param>
    /// <returns>The verdict.</returns>
    ServiceAuth Authenticate(string? name, string? token);
}

/// <summary>Where the services live and how often to look.</summary>
public sealed class ServiceRegistryOptions
{
    /// <summary>Environment variable that moves the shared folder.</summary>
    public const string DirectoryVariable = "JELLYBOOST_SERVICES_DIR";

    /// <summary>Gets or sets the shared folder.</summary>
    public string Directory { get; set; } = "/jellyboost-services";

    /// <summary>Gets or sets how often the folder is scanned.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Reads <c>&lt;dir&gt;/*/service.json</c> every <see cref="ServiceRegistryOptions.Interval"/>. A folder whose file is gone, or whose token
/// changed, invalidates the old token at the next scan. A missing folder switches the feature off (logged once).
/// </summary>
public sealed class ServiceRegistry : BackgroundService, IServiceRegistry
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ServiceRegistryOptions _options;
    private readonly ILogger<ServiceRegistry> _logger;
    private readonly object _gate = new();
    private Dictionary<string, RegisteredService> _found = new(StringComparer.Ordinal);
    private bool _warned;

    /// <summary>Initializes a new instance of the <see cref="ServiceRegistry"/> class.</summary>
    /// <param name="options">The options.</param>
    /// <param name="logger">The logger.</param>
    public ServiceRegistry(ServiceRegistryOptions options, ILogger<ServiceRegistry> logger)
    {
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool TryGet(string name, out Uri url, out string token)
    {
        lock (_gate)
        {
            if (_found.TryGetValue(name, out var s))
            {
                url = s.Url;
                token = s.Token;
                return true;
            }
        }

        url = null!;
        token = string.Empty;
        return false;
    }

    /// <inheritdoc />
    public IReadOnlyList<RegisteredService> List()
    {
        lock (_gate)
        {
            return _found.Values.OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
        }
    }

    /// <inheritdoc />
    public ServiceAuth Authenticate(string? name, string? token)
    {
        RegisteredService? service;
        lock (_gate)
        {
            service = name is not null && _found.TryGetValue(name, out var s) ? s : null;
        }

        if (service is null)
        {
            return ServiceAuth.UnknownService;
        }

        // hashed first, so the comparison is over equal lengths whatever was sent
        var sent = SHA256.HashData(Encoding.UTF8.GetBytes(token ?? string.Empty));
        var known = SHA256.HashData(Encoding.UTF8.GetBytes(service.Token));
        return !string.IsNullOrEmpty(token) && CryptographicOperations.FixedTimeEquals(sent, known) ? ServiceAuth.Ok : ServiceAuth.BadToken;
    }

    /// <summary>Scans the folder once. Callable by tests.</summary>
    public void Scan()
    {
        var root = _options.Directory;
        if (!Directory.Exists(root))
        {
            if (!_warned)
            {
                _warned = true;
                _logger.LogInformation("The services folder {Folder} does not exist: services are not discovered", root);
            }

            lock (_gate)
            {
                _found = new(StringComparer.Ordinal);
            }

            return;
        }

        var found = new Dictionary<string, RegisteredService>(StringComparer.Ordinal);
        foreach (var folder in Directory.GetDirectories(root))
        {
            var name = Path.GetFileName(folder);
            if (Read(Path.Combine(folder, "service.json")) is not { } info
                || !string.Equals(info.Name, name, StringComparison.Ordinal)
                || info.Token.Length == 0
                || !Uri.TryCreate(info.Url.TrimEnd('/') + "/", UriKind.Absolute, out var url)
                || url.Scheme is not ("http" or "https"))
            {
                continue;
            }

            found[name] = new RegisteredService(name, url, info.Token, info.Version, DateTimeOffset.UtcNow);
        }

        lock (_gate)
        {
            foreach (var gone in _found.Keys.Except(found.Keys))
            {
                _logger.LogInformation("{Service} is gone from the services folder", gone);
            }

            _found = found;
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Scan();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogWarning(e, "Scanning the services folder failed");
            }

            try
            {
                await Task.Delay(_options.Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private ServiceAnnouncement? Read(string file)
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<ServiceAnnouncement>(File.ReadAllText(file), Json) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Cannot read {File}: {Reason}", file, e.GetType().Name);
            return null;
        }
    }
}
