using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using Jellyboost.Abstractions;
using Jellyboost.Grab;
using Jellyfin.Extensions.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyboost.Releases.Api;

/// <summary>
/// The "better version" feature of the item details page: what quality tier a title has and the search for a better one
/// (jellyboost-grab). Allowed to administrators and to the users who may request in Discover.
/// </summary>
[ApiController]
[Route("Jellyboost/Releases")]
[Authorize]
[Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
public class ReleasesController : ControllerBase
{
    private const string AdministratorRole = "Administrator";

    private readonly ReleasesService _service;
    private readonly IDiscoverRequestRights? _rights;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReleasesController"/> class.
    /// </summary>
    /// <param name="service">The service.</param>
    /// <param name="rights">Who may request in Discover; without it only administrators are allowed.</param>
    public ReleasesController(ReleasesService service, IDiscoverRequestRights? rights = null)
    {
        _service = service;
        _rights = rights;
    }

    /// <summary>Gets the quality tier of a movie, episode, season or series and the better tiers that exist.</summary>
    /// <param name="itemId">The item.</param>
    /// <response code="200">Tiers returned.</response>
    /// <response code="403">The user may not use this feature.</response>
    /// <response code="404">Item not found, or not a movie, series, season or episode.</response>
    /// <response code="503">jellyboost-grab is not configured or cannot be used.</response>
    /// <returns>The tiers.</returns>
    [HttpGet("{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<JellyboostReleasesItem>> Get([FromRoute, Required] Guid itemId)
    {
        if (!Allowed())
        {
            return Forbid();
        }

        try
        {
            var item = await _service.GetAsync(itemId, HttpContext.RequestAborted).ConfigureAwait(false);
            return item is null ? NotFound() : item;
        }
        catch (GrabException e)
        {
            return Failure(e);
        }
    }

    /// <summary>
    /// Starts the search for a better version of a movie, episode, season or series. Files that are not on the library disk are
    /// brought back first and the search starts by itself (<c>preparing</c> in <c>GET {itemId}</c>). Poll <c>GET {itemId}</c> for progress.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <response code="200">Search started (or already running).</response>
    /// <response code="403">The user may not use this feature.</response>
    /// <response code="404">Item not found, or jellyboost-grab does not know its file.</response>
    /// <response code="409">Nothing to improve: every file has the best tier, or the item has no file.</response>
    /// <response code="503">jellyboost-grab is not configured or cannot be used.</response>
    /// <returns>What was started.</returns>
    [HttpPost("{itemId}/Search")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<JellyboostReleasesSearchResult>> Search([FromRoute, Required] Guid itemId)
    {
        if (!Allowed())
        {
            return Forbid();
        }

        try
        {
            if (await _service.SearchAsync(itemId, HttpContext.RequestAborted, Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId) ? userId : null).ConfigureAwait(false) is not var (outcome, result))
            {
                return NotFound();
            }

            return outcome switch
            {
                ReleasesSearchOutcome.NoFiles => Conflict(new JellyboostReleasesError { Reason = "no-files", Message = "This title has no media file." }),
                ReleasesSearchOutcome.AlreadyBest => Conflict(new JellyboostReleasesError { Reason = "already-best", Message = "Every file already has the best tier." }),
                _ => result!,
            };
        }
        catch (GrabException e)
        {
            return Failure(e);
        }
    }

    /// <summary>Cancels the running searches of an item, or its preparation. The files stay as they are.</summary>
    /// <param name="itemId">The item.</param>
    /// <response code="200">Searches cancelled.</response>
    /// <response code="403">The user may not use this feature.</response>
    /// <response code="404">Item not found.</response>
    /// <response code="503">jellyboost-grab is not configured or cannot be used.</response>
    /// <returns>How many were cancelled.</returns>
    [HttpDelete("{itemId}/Search")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<JellyboostReleasesCancelResult>> CancelSearch([FromRoute, Required] Guid itemId)
    {
        if (!Allowed())
        {
            return Forbid();
        }

        try
        {
            var cancelled = await _service.CancelAsync(itemId, HttpContext.RequestAborted).ConfigureAwait(false);
            return cancelled is null ? NotFound() : new JellyboostReleasesCancelResult { Cancelled = cancelled.Value };
        }
        catch (GrabException e)
        {
            return Failure(e);
        }
    }

    /// <summary>
    /// "Out of sync" from the player: puts back the previous file where Jellyboost merged an added subtitle or dub track into the file
    /// being played. It cannot put back just one of them, and the donor release is not blocked for the title. Open to every signed-in user, as anyone watching can
    /// tell; nothing is lost, since the previous file is kept for 30 days.
    /// </summary>
    /// <param name="itemId">The movie or episode.</param>
    /// <param name="kind">subs or dub; both when left out.</param>
    /// <response code="200">Put back.</response>
    /// <response code="400">Unknown kind.</response>
    /// <response code="404">Item not found, or nothing was added to its file (reason <c>nothing-to-undo</c>).</response>
    /// <response code="503">jellyboost-grab is not configured or cannot be used.</response>
    /// <returns>What was put back.</returns>
    [HttpPost("{itemId}/OutOfSync")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<JellyboostReleasesRevertResult>> OutOfSync([FromRoute, Required] Guid itemId, [FromQuery] string? kind = null)
    {
        if (kind is not null and not "subs" and not "dub")
        {
            return BadRequest(new JellyboostReleasesError { Reason = "bad-request", Message = "kind must be subs or dub." });
        }

        try
        {
            var user = User.FindFirst("Jellyfin-UserId")?.Value;
            var done = await _service.RevertAsync(itemId, kind, user, HttpContext.RequestAborted).ConfigureAwait(false);
            if (done is null)
            {
                return NotFound();
            }

            if (done.Count == 0)
            {
                return NotFound(new JellyboostReleasesError { Reason = "nothing-to-undo", Message = "Nothing was added to this file." });
            }

            return new JellyboostReleasesRevertResult
            {
                Reverted = done.Select(d => new JellyboostReleasesReverted { Kind = d.Kind, Language = d.Lang, Status = d.Status }).ToArray(),
            };
        }
        catch (GrabException e)
        {
            return Failure(e);
        }
    }

    private bool Allowed()
    {
        if (User.IsInRole(AdministratorRole))
        {
            return true;
        }

        return Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId) && _rights?.CanRequest(userId) == true;
    }

    private ObjectResult Failure(GrabException e)
    {
        var (status, reason) = e.Failure switch
        {
            GrabFailure.NotFound => (StatusCodes.Status404NotFound, "not-found"),
            GrabFailure.NotConfigured => (StatusCodes.Status503ServiceUnavailable, "not-configured"),
            GrabFailure.Unauthorized => (StatusCodes.Status503ServiceUnavailable, "unauthorized"),
            GrabFailure.BadRequest or GrabFailure.LtsPath => (StatusCodes.Status503ServiceUnavailable, "bad-request"),
            GrabFailure.Conflict => (StatusCodes.Status409Conflict, "conflict"),
            _ => (StatusCodes.Status503ServiceUnavailable, "unreachable"),
        };
        return StatusCode(status, new JellyboostReleasesError { Reason = reason, Message = e.Message });
    }
}
