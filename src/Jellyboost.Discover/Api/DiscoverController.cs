using System.Net;
using System.Net.Mime;
using System.Text.Json.Serialization;
using Jellyboost.Discover.Clients;
using Jellyboost.Discover.Grab;
using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Live;
using Jellyboost.Discover.Tmdb;
using Jellyboost.Grab;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Api;

public class JellyboostDiscoverRequestBody
{
    [JsonPropertyName("mediaType")] public string MediaType { get; set; } = string.Empty;
    [JsonPropertyName("tmdbId")] public int TmdbId { get; set; }
    /// <summary>TV only; null or empty = all seasons.</summary>
    [JsonPropertyName("seasons")] public List<int>? Seasons { get; set; }
}

/// <summary>Connection settings typed in the config page (not saved yet).</summary>
public class JellyboostDiscoverTestBody
{
    /// <summary>jellyboost-grab only.</summary>
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    /// <summary>jellyboost-grab token, or the TMDB token.</summary>
    [JsonPropertyName("apiKey")] public string ApiKey { get; set; } = string.Empty;
    /// <summary>jellyboost-grab only: a file holding the token, read by the server (preferred to <see cref="ApiKey"/> when it exists).</summary>
    [JsonPropertyName("tokenFile")] public string TokenFile { get; set; } = string.Empty;
}

public class JellyboostDiscoverMessageResponse
{
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
}

[ApiController]
[Route("Jellyboost/Discover")]
[Authorize]
public class DiscoverController : ControllerBase
{
    private readonly FeedService _feeds;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Func<JellyboostDiscoverConfiguration> _config;
    private readonly DiscoverLiveWebSocketListener _live;

    public DiscoverController(FeedService feeds, IHttpClientFactory httpFactory, ILoggerFactory loggerFactory, Func<JellyboostDiscoverConfiguration> config, DiscoverLiveWebSocketListener live)
    {
        _feeds = feeds;
        _httpFactory = httpFactory;
        _loggerFactory = loggerFactory;
        _config = config;
        _live = live;
    }

    private string? UserId => User.FindFirst("Jellyfin-UserId")?.Value;

    private static bool ValidMediaType(string t) => t is "movie" or "tv";

    private ObjectResult Error(ServiceException e)
    {
        var code = e.Status switch
        {
            HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => StatusCodes.Status403Forbidden,
            HttpStatusCode.Conflict => StatusCodes.Status409Conflict,
            HttpStatusCode.NotFound => StatusCodes.Status404NotFound,
            HttpStatusCode.ServiceUnavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status502BadGateway,
        };
        return StatusCode(code, new JellyboostDiscoverMessageResponse { Message = e.Message });
    }

    [HttpGet("Rows", Name = "GetDiscoverRows")]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<JellyboostDiscoverRowsResponse>> Rows(CancellationToken ct)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        try
        {
            return await _feeds.GetRowsAsync(user, ct).ConfigureAwait(false);
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    [HttpGet("Rows/{rowId}", Name = "GetDiscoverRow")]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<JellyboostDiscoverRowPage>> Row([FromRoute] string rowId, [FromQuery] int page = 1, [FromQuery] string? type = null, CancellationToken ct = default)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        try
        {
            var result = await _feeds.GetRowPageAsync(rowId, page, type, user, ct).ConfigureAwait(false);
            return result is null ? NotFound() : result;
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    /// <summary>What is downloading right now (progress, ETA) and every title's status, polled by the UI.</summary>
    [HttpGet("Live", Name = "GetDiscoverLive")]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<JellyboostDiscoverLiveInfo>> Live(CancellationToken ct)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        try
        {
            Response.Headers.CacheControl = "no-store";
            return await _feeds.GetLiveAsync(user, ct).ConfigureAwait(false);
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    [HttpGet("Catalog/{providerId:int}", Name = "GetDiscoverCatalog")]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<JellyboostDiscoverRowPage>> Catalog(
        [FromRoute] int providerId,
        [FromQuery] string type = "movie",
        [FromQuery] string sort = "popular",
        [FromQuery] int? genre = null,
        [FromQuery] int page = 1,
        CancellationToken ct = default)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        try
        {
            var result = await _feeds.GetCatalogPageAsync(providerId, type, sort, genre, page, user, ct).ConfigureAwait(false);
            return result is null ? NotFound() : result;
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    /// <summary>Movies or series matching a text, on every service (the Discover search bar).</summary>
    [HttpGet("Search", Name = "SearchDiscover")]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<JellyboostDiscoverRowPage>> Search(
        [FromQuery] string query = "",
        [FromQuery] string type = "movie",
        [FromQuery] int page = 1,
        CancellationToken ct = default)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        if (query.Length > 200)
        {
            return BadRequest(new JellyboostDiscoverMessageResponse { Message = "query is too long" });
        }

        try
        {
            var result = await _feeds.SearchAsync(query, type, page, user, ct).ConfigureAwait(false);
            return result is null ? BadRequest(new JellyboostDiscoverMessageResponse { Message = "type must be movie or tv" }) : result;
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    [HttpGet("Genres/{mediaType}", Name = "GetDiscoverGenres")]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<List<JellyboostDiscoverGenreInfo>>> Genres([FromRoute] string mediaType, CancellationToken ct)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        if (mediaType is not ("movie" or "tv"))
        {
            return NotFound();
        }

        try
        {
            return await _feeds.GetGenresAsync(mediaType, user, ct).ConfigureAwait(false);
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    [HttpGet("Details/{mediaType}/{tmdbId:int}", Name = "GetDiscoverDetails")]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<JellyboostDiscoverDetailsResponse>> Details([FromRoute] string mediaType, [FromRoute] int tmdbId, CancellationToken ct)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        if (!ValidMediaType(mediaType))
        {
            return BadRequest(new JellyboostDiscoverMessageResponse { Message = "mediaType must be movie or tv" });
        }

        try
        {
            var result = await _feeds.GetDetailsAsync(mediaType, tmdbId, user, ct).ConfigureAwait(false);
            return result is null ? NotFound() : result;
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    /// <summary>The YouTube trailer a Discover card plays while hovered.</summary>
    [HttpGet("Trailer/{mediaType}/{tmdbId:int}", Name = "GetDiscoverTrailer")]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<JellyboostDiscoverTrailerResponse>> Trailer([FromRoute] string mediaType, [FromRoute] int tmdbId, CancellationToken ct)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        if (!ValidMediaType(mediaType))
        {
            return BadRequest(new JellyboostDiscoverMessageResponse { Message = "mediaType must be movie or tv" });
        }

        try
        {
            var id = await _feeds.GetTrailerAsync(mediaType, tmdbId, user, ct).ConfigureAwait(false);
            Response.Headers.CacheControl = "private, max-age=86400";
            return new JellyboostDiscoverTrailerResponse { YouTubeId = id };
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    [HttpPost("Request", Name = "CreateDiscoverRequest")]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<JellyboostDiscoverMessageResponse>> CreateRequest([FromBody] JellyboostDiscoverRequestBody body, CancellationToken ct)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        if (!ValidMediaType(body.MediaType) || body.TmdbId <= 0 || body.Seasons?.Any(s => s <= 0) == true)
        {
            return BadRequest(new JellyboostDiscoverMessageResponse { Message = "invalid request" });
        }

        try
        {
            await _feeds.RequestAsync(body.MediaType, body.TmdbId, body.Seasons, user, User.Identity?.Name, ct).ConfigureAwait(false);
            _live.NotifyChanged();
            return new JellyboostDiscoverMessageResponse { Message = "ok" };
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    /// <summary>
    /// "Recommended for you" from the caller's own watch history: titles of the library they have not
    /// watched (owned=true), or titles not in the library (owned=false). type: movie, tv or all.
    /// </summary>
    [HttpGet("Recommendations", Name = "GetDiscoverRecommendations")]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<JellyboostDiscoverRowPage>> Recommendations([FromQuery] string type = "all", [FromQuery] bool owned = false, CancellationToken ct = default)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        if (type is not ("movie" or "tv" or "all"))
        {
            return BadRequest(new JellyboostDiscoverMessageResponse { Message = "type must be movie, tv or all" });
        }

        try
        {
            return await _feeds.GetRecommendationsAsync(user, type, owned, ct).ConfigureAwait(false);
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    /// <summary>Asks jellyboost-grab to search again for a wanted title that was not found (series: the given seasons, none = all).</summary>
    [HttpPost("Search", Name = "SearchDiscoverAgain")]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<JellyboostDiscoverMessageResponse>> SearchAgain([FromBody] JellyboostDiscoverRequestBody body, CancellationToken ct)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        if (!ValidMediaType(body.MediaType) || body.TmdbId <= 0 || body.Seasons?.Any(s => s <= 0) == true)
        {
            return BadRequest(new JellyboostDiscoverMessageResponse { Message = "invalid request" });
        }

        try
        {
            await _feeds.SearchAgainAsync(body.MediaType, body.TmdbId, body.Seasons, user, ct).ConfigureAwait(false);
            _live.NotifyChanged();
            return new JellyboostDiscoverMessageResponse { Message = "ok" };
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    /// <summary>Services and rows as used (the defaults when nothing is configured yet), for the config page.</summary>
    [HttpGet("Config/Effective", Name = "GetDiscoverEffectiveConfig")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public ActionResult<object> Effective()
    {
        var cfg = _config();
        var services = cfg.EffectiveServices();
        return new
        {
            services,
            rows = cfg.EffectiveRows(),
            defaultRows = JellyboostDiscoverConfiguration.DefaultRows(services),
        };
    }

    /// <summary>Config page "Test": TMDB or jellyboost-grab, with the values typed in the form (not yet saved).</summary>
    [HttpPost("Test/{service}", Name = "TestDiscoverService")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
    public async Task<ActionResult<JellyboostDiscoverMessageResponse>> Test([FromRoute] string service, [FromBody] JellyboostDiscoverTestBody body, CancellationToken ct)
    {
        try
        {
            if (service == "tmdb")
            {
                var tmdb = new TmdbClient(_httpFactory, () => new TmdbOptions { Url = _config().TmdbBaseUrl, Token = body.ApiKey }, _loggerFactory.CreateLogger<TmdbClient>());
                await tmdb.TestAsync(ct).ConfigureAwait(false);
                return new JellyboostDiscoverMessageResponse { Message = "Connected to TMDB" };
            }

            if (service != "grab")
            {
                return NotFound();
            }

            var grab = new GrabClient(
                _httpFactory,
                new GrabConnectionProvider(() => new JellyboostGrabConfiguration { Url = body.Url, TokenFile = body.TokenFile, Token = body.ApiKey }, _ => null, _loggerFactory.CreateLogger<GrabConnectionProvider>()),
                _loggerFactory.CreateLogger<GrabClient>());
            var health = await grab.GetHealthAsync(ct).ConfigureAwait(false);

            // /health needs no token: a call that does is what tells a wrong one
            await grab.GetDownloadsAsync(true, null, ct).ConfigureAwait(false);
            return new JellyboostDiscoverMessageResponse { Message = $"Connected to jellyboost-grab ({health.Titles} titles{(health.DryRun ? ", dry run" : string.Empty)})" };
        }
        catch (GrabException e)
        {
            return Error(GrabLibrary.ServiceExceptionOf(e));
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
        catch (Exception e) when (e is UriFormatException or InvalidOperationException)
        {
            return BadRequest(new JellyboostDiscoverMessageResponse { Message = "Invalid URL" });
        }
    }
}
