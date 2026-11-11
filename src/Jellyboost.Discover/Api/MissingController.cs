using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Mime;
using Jellyboost.Discover.Clients;
using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Live;
using Jellyfin.Extensions.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyboost.Discover.Api;

/// <summary>
/// The missing seasons and episodes the series and season pages list next to what Jellyfin has, and requesting them. Anyone may
/// see them; only the users who may request in Discover may ask for them.
/// </summary>
[ApiController]
[Route("Jellyboost/Discover/Missing")]
[Authorize]
[Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
public class MissingController : ControllerBase
{
    private readonly MissingService _missing;
    private readonly DiscoverLiveWebSocketListener _live;

    public MissingController(MissingService missing, DiscoverLiveWebSocketListener live)
    {
        _missing = missing;
        _live = live;
    }

    private string? UserId => User.FindFirst("Jellyfin-UserId")?.Value;

    /// <summary>A series: its seasons and what each lacks. A season: that season with its episodes.</summary>
    /// <param name="itemId">A Series or Season item.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <response code="200">Seasons returned.</response>
    /// <response code="404">Not a series or season, or no TMDB id.</response>
    /// <response code="503">jellyboost-grab is not configured or cannot be used.</response>
    /// <returns>The seasons.</returns>
    [HttpGet("{itemId}", Name = "GetDiscoverMissing")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<JellyboostMissingResponse>> Get([FromRoute, Required] Guid itemId, CancellationToken ct)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        try
        {
            var result = await _missing.GetAsync(itemId, user, ct).ConfigureAwait(false);
            return result is null ? NotFound() : result;
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    /// <summary>Requests missing seasons (their aired and upcoming episodes) and single episodes of a series.</summary>
    /// <param name="itemId">A Series or Season item.</param>
    /// <param name="body">What to request.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <response code="200">Requested: jellyboost-grab searches for them now.</response>
    /// <response code="400">Nothing to request.</response>
    /// <response code="403">The user may not request.</response>
    /// <response code="404">Not a series or season, or no TMDB id.</response>
    /// <response code="409">Something asked is already there, already requested, or not aired.</response>
    /// <returns>A message.</returns>
    [HttpPost("{itemId}/Request", Name = "RequestDiscoverMissing")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<JellyboostDiscoverMessageResponse>> CreateRequest([FromRoute, Required] Guid itemId, [FromBody] JellyboostMissingRequestBody body, CancellationToken ct)
    {
        if (UserId is not { } user)
        {
            return Unauthorized();
        }

        try
        {
            await _missing.RequestAsync(itemId, body, user, User.Identity?.Name, ct).ConfigureAwait(false);
            _live.NotifyChanged();
            return new JellyboostDiscoverMessageResponse { Message = "ok" };
        }
        catch (ServiceException e)
        {
            return Error(e);
        }
    }

    private ObjectResult Error(ServiceException e)
    {
        var code = e.Status switch
        {
            HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => StatusCodes.Status403Forbidden,
            HttpStatusCode.BadRequest => StatusCodes.Status400BadRequest,
            HttpStatusCode.Conflict => StatusCodes.Status409Conflict,
            HttpStatusCode.NotFound => StatusCodes.Status404NotFound,
            HttpStatusCode.ServiceUnavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status502BadGateway,
        };
        return StatusCode(code, new JellyboostDiscoverMessageResponse { Message = e.Message });
    }
}
