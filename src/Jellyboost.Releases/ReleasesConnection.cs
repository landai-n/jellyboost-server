using Jellyboost.Releases.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Releases;

/// <summary>Where arr-releases is and the token to call it with. The token is kept out of <see cref="ToString"/>.</summary>
public sealed class ReleasesConnection
{
    /// <summary>Initializes a new instance of the <see cref="ReleasesConnection"/> class.</summary>
    /// <param name="baseUrl">The base URL, absolute http or https.</param>
    /// <param name="token">The bearer token, if the service wants one.</param>
    public ReleasesConnection(Uri baseUrl, string? token)
    {
        BaseUrl = baseUrl;
        Token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }

    /// <summary>Gets the base URL.</summary>
    public Uri BaseUrl { get; }

    /// <summary>Gets the bearer token; never log or return it.</summary>
    public string? Token { get; }

    /// <inheritdoc />
    public override string ToString() => BaseUrl.GetLeftPart(UriPartial.Authority);
}

/// <summary>Supplies the arr-releases connection at call time.</summary>
public interface IReleasesConnectionProvider
{
    /// <summary>Gets the connection.</summary>
    /// <returns>The connection, or null when arr-releases is not configured.</returns>
    /// <exception cref="ReleasesException">The token file is configured but cannot be read.</exception>
    ReleasesConnection? Get();
}

/// <summary>
/// Connection from the <c>ARR_RELEASES_URL</c> / <c>ARR_RELEASES_TOKEN_FILE</c> environment variables, falling back to the
/// <c>jellyboost-releases</c> settings. The token file is read again when it changes, so a rotated secret applies at once.
/// </summary>
public sealed class ReleasesConnectionProvider : IReleasesConnectionProvider
{
    /// <summary>Environment variable holding the base URL of arr-releases.</summary>
    public const string UrlVariable = "ARR_RELEASES_URL";

    /// <summary>Environment variable holding the path of the token file.</summary>
    public const string TokenFileVariable = "ARR_RELEASES_TOKEN_FILE";

    private readonly Func<JellyboostReleasesConfiguration> _config;
    private readonly Func<string, string?> _env;
    private readonly ILogger<ReleasesConnectionProvider> _logger;
    private readonly object _gate = new();
    private string? _cachedFile;
    private DateTime _cachedStamp;
    private long _cachedLength;
    private string? _cachedToken;

    /// <summary>Initializes a new instance of the <see cref="ReleasesConnectionProvider"/> class.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="env">Reads an environment variable.</param>
    /// <param name="logger">The logger.</param>
    public ReleasesConnectionProvider(Func<JellyboostReleasesConfiguration> config, Func<string, string?> env, ILogger<ReleasesConnectionProvider> logger)
    {
        _config = config;
        _env = env;
        _logger = logger;
    }

    /// <summary>Creates the provider over the server settings and the process environment.</summary>
    /// <param name="manager">The server configuration manager.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>The provider.</returns>
    public static ReleasesConnectionProvider Create(IServerConfigurationManager manager, ILogger<ReleasesConnectionProvider> logger)
        => new(() => manager.GetConfiguration<JellyboostReleasesConfiguration>(JellyboostReleasesConfiguration.Key), Environment.GetEnvironmentVariable, logger);

    /// <inheritdoc />
    public ReleasesConnection? Get()
    {
        var config = _config();
        var url = FirstNonEmpty(_env(UrlVariable), config.Url);
        if (url is null || !Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var baseUrl) || baseUrl.Scheme is not ("http" or "https"))
        {
            return null;
        }

        var file = FirstNonEmpty(_env(TokenFileVariable), config.TokenFile);
        return new ReleasesConnection(baseUrl, file is null ? null : ReadToken(file));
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
                    throw new ReleasesException(ReleasesFailure.NotConfigured, "The arr-releases token file is empty.");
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
            _logger.LogWarning("The arr-releases token file {File} cannot be read: {Reason}", file, e.GetType().Name);
            throw new ReleasesException(ReleasesFailure.NotConfigured, "The arr-releases token file cannot be read.");
        }
    }
}
