using Jellyboost.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Grab;

/// <summary>Where jellyboost-grab is and the token to call it with. The token is kept out of <see cref="ToString"/>.</summary>
public sealed class GrabConnection
{
    /// <summary>Initializes a new instance of the <see cref="GrabConnection"/> class.</summary>
    /// <param name="baseUrl">The base URL, absolute http or https.</param>
    /// <param name="token">The bearer token.</param>
    public GrabConnection(Uri baseUrl, string? token)
    {
        BaseUrl = baseUrl;
        Token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }

    /// <summary>Gets the base URL (ends with a slash).</summary>
    public Uri BaseUrl { get; }

    /// <summary>Gets the bearer token; never log or return it.</summary>
    public string? Token { get; }

    /// <summary>Parses a base URL.</summary>
    /// <param name="url">The URL as typed.</param>
    /// <param name="baseUrl">The absolute http or https URL, with a trailing slash.</param>
    /// <returns>True when <paramref name="url"/> is usable.</returns>
    public static bool TryParseUrl(string? url, out Uri baseUrl)
    {
        baseUrl = null!;
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https"))
        {
            return false;
        }

        baseUrl = parsed;
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => BaseUrl.GetLeftPart(UriPartial.Authority);
}

/// <summary>Supplies the jellyboost-grab connection at call time.</summary>
public interface IGrabConnectionProvider
{
    /// <summary>Gets the connection.</summary>
    /// <returns>The connection, or null when jellyboost-grab is not configured.</returns>
    /// <exception cref="GrabException">The token file is configured but cannot be read.</exception>
    GrabConnection? Get();
}

/// <summary>A fixed connection (the config page's "Test" with values typed in the form, tests).</summary>
public sealed class StaticGrabConnectionProvider : IGrabConnectionProvider
{
    private readonly GrabConnection? _connection;

    /// <summary>Initializes a new instance of the <see cref="StaticGrabConnectionProvider"/> class.</summary>
    /// <param name="connection">The connection, or null for "not configured".</param>
    public StaticGrabConnectionProvider(GrabConnection? connection) => _connection = connection;

    /// <inheritdoc />
    public GrabConnection? Get() => _connection;
}

/// <summary>
/// Connection from what jellyboost-grab announced in the services folder (<see cref="IServiceRegistry"/>), unless an override names
/// a URL: the <c>JELLYBOOST_GRAB_URL</c> / <c>JELLYBOOST_GRAB_TOKEN_FILE</c> environment variables, then the <c>jellyboost-grab</c> settings. The token file is read again when it changes, so a rotated secret applies at once.
/// </summary>
public sealed class GrabConnectionProvider : IGrabConnectionProvider
{
    /// <summary>Environment variable holding the base URL of jellyboost-grab.</summary>
    public const string UrlVariable = "JELLYBOOST_GRAB_URL";

    /// <summary>The name jellyboost-grab announces itself under.</summary>
    public const string ServiceName = "jellyboost-grab";

    /// <summary>Environment variable holding the path of the token file.</summary>
    public const string TokenFileVariable = "JELLYBOOST_GRAB_TOKEN_FILE";

    private readonly Func<JellyboostGrabConfiguration> _config;
    private readonly Func<string, string?> _env;
    private readonly ILogger<GrabConnectionProvider> _logger;
    private readonly IServiceRegistry? _registry;
    private readonly object _gate = new();
    private string? _cachedFile;
    private DateTime _cachedStamp;
    private long _cachedLength;
    private string? _cachedToken;

    /// <summary>Initializes a new instance of the <see cref="GrabConnectionProvider"/> class.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="env">Reads an environment variable.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="registry">The services that announced themselves.</param>
    public GrabConnectionProvider(Func<JellyboostGrabConfiguration> config, Func<string, string?> env, ILogger<GrabConnectionProvider> logger, IServiceRegistry? registry = null)
    {
        _registry = registry;
        _config = config;
        _env = env;
        _logger = logger;
    }

    /// <summary>Creates the provider over the server settings and the process environment.</summary>
    /// <param name="manager">The server configuration manager.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="registry">The services that announced themselves.</param>
    /// <returns>The provider.</returns>
    public static GrabConnectionProvider Create(IServerConfigurationManager manager, ILogger<GrabConnectionProvider> logger, IServiceRegistry? registry = null)
        => new(() => manager.GetConfiguration<JellyboostGrabConfiguration>(JellyboostGrabConfiguration.Key), Environment.GetEnvironmentVariable, logger, registry);

    /// <inheritdoc />
    public GrabConnection? Get()
    {
        var config = _config();
        if (!GrabConnection.TryParseUrl(FirstNonEmpty(_env(UrlVariable), config.Url), out var baseUrl))
        {
            // nothing typed: what the service announced
            return _registry is not null && _registry.TryGet(ServiceName, out var announced, out var announcedToken) ? new GrabConnection(announced, announcedToken) : null;
        }

        var file = FirstNonEmpty(_env(TokenFileVariable), config.TokenFile);
        if (file is not null && File.Exists(file))
        {
            return new GrabConnection(baseUrl, ReadToken(file));
        }

        // no such file: the token typed in the settings, else the missing file is the problem
        if (FirstNonEmpty(config.Token) is { } token)
        {
            return new GrabConnection(baseUrl, token);
        }

        if (_registry is not null && _registry.TryGet(ServiceName, out _, out var registered))
        {
            return new GrabConnection(baseUrl, registered);
        }

        if (file is not null)
        {
            _logger.LogWarning("The jellyboost-grab token file {File} does not exist", file);
            throw new GrabException(GrabFailure.NotConfigured, "The jellyboost-grab token file cannot be read.");
        }

        return new GrabConnection(baseUrl, null);
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.Select(v => v?.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v));

    private string ReadToken(string file)
    {
        try
        {
            var info = new FileInfo(file);
            lock (_gate)
            {
                if (_cachedToken is not null && _cachedFile == file && info.Exists && info.LastWriteTimeUtc == _cachedStamp && info.Length == _cachedLength)
                {
                    return _cachedToken;
                }

                var token = File.ReadAllText(file).Trim();
                if (token.Length == 0)
                {
                    throw new GrabException(GrabFailure.NotConfigured, "The jellyboost-grab token file is empty.");
                }

                _cachedFile = file;
                _cachedStamp = info.LastWriteTimeUtc;
                _cachedLength = info.Length;
                _cachedToken = token;
                return token;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the message names the file (a path, not a secret) but never its content
            _logger.LogWarning("The jellyboost-grab token file {File} cannot be read: {Reason}", file, e.GetType().Name);
            throw new GrabException(GrabFailure.NotConfigured, "The jellyboost-grab token file cannot be read.");
        }
    }
}
