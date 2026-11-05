using System.Globalization;
using System.Net.Mime;
using System.Text.Json.Serialization;
using Jellyboost.Languages;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Providers.Plugins.Tmdb;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyboost.Services.Api;

/// <summary>One movie, series or episode, as a service reads it.</summary>
// The service endpoints answer in the contract's camelCase (jellyboost-grab CONTRACT.md), not Jellyfin's PascalCase.
public class JellyboostLibraryItem
{
    /// <summary>Gets or sets the Jellyfin item id (N format).</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets movie, series or episode.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets the original title.</summary>
    [JsonPropertyName("originalTitle")]
    public string? OriginalTitle { get; set; }

    /// <summary>Gets or sets the year.</summary>
    [JsonPropertyName("year")]
    public int? Year { get; set; }

    /// <summary>Gets or sets the path as Jellyfin sees it: the folder of a series, the video file of an episode or a movie.</summary>
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    /// <summary>Gets or sets the TMDB id.</summary>
    [JsonPropertyName("tmdbId")]
    public int? TmdbId { get; set; }

    /// <summary>Gets or sets the IMDb id.</summary>
    [JsonPropertyName("imdbId")]
    public string? ImdbId { get; set; }

    /// <summary>Gets or sets the TVDB id.</summary>
    [JsonPropertyName("tvdbId")]
    public int? TvdbId { get; set; }

    /// <summary>Gets or sets the series of an episode (N format).</summary>
    [JsonPropertyName("seriesId")]
    public string? SeriesId { get; set; }

    /// <summary>Gets or sets the season number of an episode.</summary>
    [JsonPropertyName("season")]
    public int? Season { get; set; }

    /// <summary>Gets or sets the episode number.</summary>
    [JsonPropertyName("episode")]
    public int? Episode { get; set; }
}

/// <summary>A page of the library.</summary>
public class JellyboostLibraryPage
{
    /// <summary>Gets or sets the items.</summary>
    [JsonPropertyName("items")]
    public IReadOnlyList<JellyboostLibraryItem> Items { get; set; } = [];

    /// <summary>Gets or sets how many items match.</summary>
    [JsonPropertyName("total")]
    public int Total { get; set; }
}

/// <summary>Body of <c>POST Scan</c>.</summary>
public class JellyboostScanRequest
{
    /// <summary>Gets or sets the folders to scan.</summary>
    [JsonPropertyName("paths")]
    public List<string> Paths { get; set; } = [];
}

/// <summary>What the household and each user understand.</summary>
public class JellyboostServiceLanguages
{
    /// <summary>Gets or sets the household languages.</summary>
    [JsonPropertyName("household")]
    public IReadOnlyList<string> Household { get; set; } = [];

    /// <summary>Gets or sets one entry per user, without a name or an id.</summary>
    [JsonPropertyName("users")]
    public IReadOnlyList<JellyboostServiceUserLanguages> Users { get; set; } = [];
}

/// <summary>The languages of one user.</summary>
public class JellyboostServiceUserLanguages
{
    /// <summary>Gets or sets the metadata language.</summary>
    [JsonPropertyName("metadataLanguage")]
    public string? MetadataLanguage { get; set; }

    /// <summary>Gets or sets the languages understood.</summary>
    [JsonPropertyName("understood")]
    public IReadOnlyList<string> Understood { get; set; } = [];
}

/// <summary>A service as the dashboard lists it.</summary>
public class JellyboostServiceInfo
{
    /// <summary>Gets or sets the name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the version it announced.</summary>
    public string? Version { get; set; }

    /// <summary>Gets or sets a value indicating whether <c>GET {url}/health</c> answered within 2 seconds.</summary>
    public bool Reachable { get; set; }

    /// <summary>Gets or sets when its announcement was last read.</summary>
    public DateTimeOffset LastSeen { get; set; }

    /// <summary>Gets or sets the version this build of Jellyboost was made for (from <c>grab.ref</c>) when the service is jellyboost-grab; null for others.</summary>
    public string? ExpectedVersion { get; set; }
}

/// <summary>
/// The endpoints services call (<c>X-Jellyboost-Service</c> and <c>X-Jellyboost-Token</c>, matched against what the service
/// announced; nothing else is accepted and the token is good for nothing else) and the admin list of services.
/// </summary>
[ApiController]
[Route("Jellyboost/Services")]
[Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
public class ServicesController : ControllerBase
{
    /// <summary>The header that names the calling service.</summary>
    public const string ServiceHeader = "X-Jellyboost-Service";

    /// <summary>The header that carries its token.</summary>
    public const string TokenHeader = "X-Jellyboost-Token";

    /// <summary>The most items one page of the library holds.</summary>
    public const int MaxLimit = 2000;

    private readonly IServiceRegistry _registry;
    private readonly IHttpClientFactory _http;
    private readonly ILibraryManager _library;
    private readonly ILibraryMonitor _monitor;
    private readonly IApplicationHost _host;
    private readonly IUserLanguageList _languages;

    /// <summary>Initializes a new instance of the <see cref="ServicesController"/> class.</summary>
    /// <param name="registry">The registry.</param>
    /// <param name="http">The HTTP client factory.</param>
    /// <param name="library">The library.</param>
    /// <param name="monitor">The library monitor.</param>
    /// <param name="host">The application host.</param>
    /// <param name="languages">The users' languages.</param>
    public ServicesController(IServiceRegistry registry, IHttpClientFactory http, ILibraryManager library, ILibraryMonitor monitor, IApplicationHost host, IUserLanguageList languages)
    {
        _registry = registry;
        _http = http;
        _library = library;
        _monitor = monitor;
        _host = host;
        _languages = languages;
    }

    /// <summary>Lists the services with whether they answer, for the dashboard.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The services.</returns>
    [HttpGet(Name = "GetJellyboostServices")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<IReadOnlyList<JellyboostServiceInfo>>> Get(CancellationToken ct)
    {
        var list = _registry.List();
        var reachable = await Task.WhenAll(list.Select(s => ReachableAsync(s.Url, ct))).ConfigureAwait(false);
        return list.Select((s, i) => new JellyboostServiceInfo
        {
            Name = s.Name,
            Url = s.Url.ToString().TrimEnd('/'),
            Version = s.Version,
            Reachable = reachable[i],
            LastSeen = s.LastSeen,
            ExpectedVersion = s.Name == "jellyboost-grab" ? ExpectedGrabVersion() : null,
        }).ToList();
    }

    /// <summary>Pages through the movies, series and episodes of the library.</summary>
    /// <param name="kind">movie, series or episode.</param>
    /// <param name="seriesId">Only the episodes of this series.</param>
    /// <param name="startIndex">The first item.</param>
    /// <param name="limit">The page size.</param>
    /// <returns>The page.</returns>
    [HttpGet("Library")]
    [AllowAnonymous]
    public ActionResult<JellyboostLibraryPage> Library([FromQuery] string? kind, [FromQuery] string? seriesId, [FromQuery] int startIndex = 0, [FromQuery] int limit = 500)
    {
        if (Refuse() is { } refused)
        {
            return refused;
        }

        var type = kind switch
        {
            "movie" => BaseItemKind.Movie,
            "series" => BaseItemKind.Series,
            "episode" => BaseItemKind.Episode,
            _ => (BaseItemKind?)null,
        };
        if (type is null || startIndex < 0 || limit is < 1 or > MaxLimit)
        {
            return Error(400, "kind must be movie, series or episode; startIndex >= 0; 1 <= limit <= " + MaxLimit.ToString(CultureInfo.InvariantCulture));
        }

        var query = new InternalItemsQuery
        {
            IncludeItemTypes = [type.Value],
            Recursive = true,
            IsVirtualItem = false,
        };
        if (seriesId is not null)
        {
            if (!Guid.TryParse(seriesId, out var series))
            {
                return Error(400, "seriesId is not an id");
            }

            query.AncestorIds = [series];
        }

        // ordered by name, then id, so pages are stable even when names repeat (a few thousand items: sorted in memory)
        var all = _library.GetItemList(query)
            .OrderBy(i => i.Name ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(i => i.Id)
            .ToList();
        return new JellyboostLibraryPage { Items = all.Skip(startIndex).Take(limit).Select(Map).ToList(), Total = all.Count };
    }

    /// <summary>
    /// Has Jellyfin look at folders. Every path must be a library folder or inside one. Each is reported to the library monitor as
    /// changed, the way a file system event would: Jellyfin then refreshes the item that contains it after its usual delay, and also
    /// finds a folder that has no item yet, which a refresh of a known item could not.
    /// </summary>
    /// <param name="request">The folders.</param>
    /// <returns>No content.</returns>
    [HttpPost("Scan")]
    [AllowAnonymous]
    public IActionResult Scan([FromBody] JellyboostScanRequest request)
    {
        if (Refuse() is { } refused)
        {
            return refused;
        }

        if (request.Paths.Count == 0 || request.Paths.Any(p => string.IsNullOrWhiteSpace(p) || p.Contains("..", StringComparison.Ordinal)))
        {
            return Error(400, "paths must be a list of folders");
        }

        var roots = _library.GetVirtualFolders().SelectMany(f => f.Locations).Select(Normalize).ToList();
        var outside = request.Paths.Where(p => !roots.Any(r => Normalize(p) == r || Normalize(p).StartsWith(r + "/", StringComparison.Ordinal))).ToList();
        if (outside.Count > 0)
        {
            return Error(400, "not in a library folder: " + string.Join(", ", outside));
        }

        foreach (var path in request.Paths)
        {
            _monitor.ReportFileSystemChanged(path);
        }

        return NoContent();
    }

    /// <summary>Gets the household languages and what each user understands, without names or ids.</summary>
    /// <returns>The languages.</returns>
    [HttpGet("Languages")]
    [AllowAnonymous]
    public ActionResult<JellyboostServiceLanguages> Languages()
    {
        if (Refuse() is { } refused)
        {
            return refused;
        }

        return new JellyboostServiceLanguages
        {
            Household = LanguageTags.Household,
            Users = _languages.All().Select(u => new JellyboostServiceUserLanguages { MetadataLanguage = u.MetadataLanguage, Understood = u.Understood }).ToList(),
        };
    }

    /// <summary>Gets the TMDB key: the plugin's when set, else the one Jellyfin ships with.</summary>
    /// <returns>The key.</returns>
    [HttpGet("Tmdb")]
    [AllowAnonymous]
    public ActionResult<object> Tmdb()
    {
        if (Refuse() is { } refused)
        {
            return refused;
        }

        var key = Plugin.Instance?.Configuration.TmdbApiKey;
        return new { apiKey = string.IsNullOrWhiteSpace(key) ? TmdbUtils.ApiKey : key };
    }

    /// <summary>Tells the service it is known and which Jellyboost it talks to.</summary>
    /// <returns>The name and version.</returns>
    [HttpGet("Ping")]
    [AllowAnonymous]
    public ActionResult<object> Ping()
    {
        if (Refuse() is { } refused)
        {
            return refused;
        }

        return new { name = Request.Headers[ServiceHeader].ToString(), jellyboostVersion = _host.ApplicationVersionString };
    }

    /// <summary>Gets the version of jellyboost-grab this build was made for, from <c>grab.ref</c>.</summary>
    /// <returns>The version, or null when the pin is not set.</returns>
    public static string? ExpectedGrabVersion()
    {
        using var stream = typeof(ServicesController).Assembly.GetManifestResourceStream("grab.ref");
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        var line = reader.ReadToEnd().Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("version=", StringComparison.Ordinal));
        var version = line?["version=".Length..];
        return string.IsNullOrEmpty(version) || version == "0.0.0" ? null : version;
    }

    private static string Normalize(string path) => GrabPath(path);

    private static string GrabPath(string path)
    {
        var p = path.Replace('\\', '/');
        return p.Length > 1 ? p.TrimEnd('/') : p;
    }

    private static JellyboostLibraryItem Map(BaseItem item)
    {
        int? Number(MediaBrowser.Model.Entities.MetadataProvider provider) => int.TryParse(item.GetProviderId(provider), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        var episode = item as Episode;
        return new JellyboostLibraryItem
        {
            Id = item.Id.ToString("N"),
            Kind = item is Series ? "series" : episode is not null ? "episode" : "movie",
            Name = item.Name,
            OriginalTitle = item.OriginalTitle,
            Year = item.ProductionYear,
            Path = item.Path,
            TmdbId = Number(MediaBrowser.Model.Entities.MetadataProvider.Tmdb),
            ImdbId = item.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Imdb),
            TvdbId = Number(MediaBrowser.Model.Entities.MetadataProvider.Tvdb),
            SeriesId = episode?.SeriesId is { } s && s != Guid.Empty ? s.ToString("N") : null,
            Season = episode?.ParentIndexNumber,
            Episode = episode?.IndexNumber,
        };
    }

    private ObjectResult Error(int status, string message) => StatusCode(status, new { error = message });

    /// <summary>The refusal for a call that does not carry a service's current token, or null when it does.</summary>
    private ObjectResult? Refuse()
        => _registry.Authenticate(Request.Headers[ServiceHeader].FirstOrDefault(), Request.Headers[TokenHeader].FirstOrDefault()) switch
        {
            ServiceAuth.Ok => null,
            ServiceAuth.UnknownService => Error(StatusCodes.Status404NotFound, "unknown service"),
            _ => Error(StatusCodes.Status401Unauthorized, "missing or wrong token"),
        };

    private async Task<bool> ReachableAsync(Uri url, CancellationToken ct)
    {
        try
        {
            using var http = _http.CreateClient(ServicesServiceCollectionExtensions.HttpClientName);
            using var response = await http.GetAsync(new Uri(url, "health"), ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
