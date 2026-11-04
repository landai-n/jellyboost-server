using System.Net.Mime;
using Jellyboost.Data.Entities;
using Jellyfin.Extensions.Json;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyboost.Prune.Api;

/// <summary>
/// "Leaving Jellyboost soon": the titles announced for deletion because storage runs low, and the controls of the automatic
/// pruning. Any signed-in user sees the notices of the titles they can see; administrators and the people who may request in
/// Discover can keep a title; the rest is for administrators.
/// </summary>
[ApiController]
[Route("Jellyboost/Prune")]
[Authorize]
[Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
public class PruneController : ControllerBase
{
    private const string AdministratorRole = "Administrator";

    private readonly PruneService _service;
    private readonly ILibraryManager _libraryManager;

    /// <summary>Initializes a new instance of the <see cref="PruneController"/> class.</summary>
    /// <param name="service">The pruning service.</param>
    /// <param name="libraryManager">The library manager (names of seasons).</param>
    public PruneController(PruneService service, ILibraryManager libraryManager)
    {
        _service = service;
        _libraryManager = libraryManager;
    }

    private bool IsAdministrator => User.IsInRole(AdministratorRole);

    private Guid? UserId => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : null;

    /// <summary>Gets the titles leaving soon that the calling user can see (library access and parental rating respected).</summary>
    /// <response code="200">Notices returned (empty when nothing is leaving).</response>
    /// <returns>The notices, soonest first.</returns>
    [HttpGet("Notices")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<JellyboostPruneNotices>> GetNotices()
    {
        if (UserId is not { } userId)
        {
            return new JellyboostPruneNotices();
        }

        var canKeep = _service.CanKeep(userId, IsAdministrator);
        var now = DateTime.UtcNow;
        var notices = await _service.GetVisibleNoticesAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        return new JellyboostPruneNotices { CanKeep = canKeep, Notices = notices.Select(n => Map(n, now, canKeep, false)).ToArray() };
    }

    /// <summary>Keeps a title: it stays, and the next candidate takes its place with a fresh countdown.</summary>
    /// <param name="noticeId">The notice.</param>
    /// <response code="200">Kept (or already kept).</response>
    /// <response code="403">The user may not keep titles.</response>
    /// <response code="404">No such notice.</response>
    /// <response code="409">The notice is no longer pending.</response>
    /// <returns>The kept notice and the notices that replace it.</returns>
    [HttpPost("Notices/{noticeId}/Keep")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<JellyboostPruneKeepResult>> Keep([FromRoute] Guid noticeId)
    {
        if (UserId is not { } userId || !_service.CanKeep(userId, IsAdministrator))
        {
            return Forbid();
        }

        // nobody keeps what they cannot see (an administrator sees everything)
        if (!IsAdministrator && (await _service.GetVisibleNoticesAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false)).All(n => n.Id != noticeId))
        {
            return NotFound();
        }

        var result = await _service.KeepAsync(noticeId, userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        return result.Outcome switch
        {
            "kept" or "already-kept" => new JellyboostPruneKeepResult
            {
                Kept = Map(result.Notice!, now, true, IsAdministrator),
                Replacements = result.Replacements.Select(n => Map(n, now, true, IsAdministrator)).ToArray(),
            },
            "not-found" => NotFound(),
            _ => Conflict("The title is no longer leaving."),
        };
    }

    /// <summary>Undoes a keep: the title is announced again and the notices that replaced it are withdrawn. Only for a recent keep.</summary>
    /// <param name="noticeId">The notice.</param>
    /// <response code="200">Undone.</response>
    /// <response code="403">The user may not keep titles.</response>
    /// <response code="404">No such notice.</response>
    /// <response code="409">The notice is not kept, or was kept too long ago.</response>
    /// <returns>The notice, pending again.</returns>
    [HttpDelete("Notices/{noticeId}/Keep")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<JellyboostPruneNotice>> UndoKeep([FromRoute] Guid noticeId)
    {
        if (UserId is not { } userId || !_service.CanKeep(userId, IsAdministrator))
        {
            return Forbid();
        }

        var result = await _service.UndoKeepAsync(noticeId, HttpContext.RequestAborted).ConfigureAwait(false);
        return result.Outcome switch
        {
            "undone" => Map(result.Notice!, DateTime.UtcNow, true, IsAdministrator),
            "not-found" => NotFound(),
            _ => Conflict("This title was not kept recently."),
        };
    }

    /// <summary>Gets the dry run: space, what would be announced now, the candidates after that, and what is left alone and why.</summary>
    /// <response code="200">Preview returned.</response>
    /// <returns>The preview.</returns>
    [HttpGet("Preview")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<JellyboostPrunePreview>> GetPreview()
    {
        var now = DateTime.UtcNow;
        var p = await _service.PreviewAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return new JellyboostPrunePreview
        {
            Enabled = p.Settings.Enabled,
            LowPercent = p.Settings.LowPercent,
            TargetPercent = p.Settings.TargetPercent,
            NoticeDays = p.Settings.NoticeDays,
            Space = new JellyboostPruneSpace { Known = p.Space.Known, TotalBytes = p.Space.TotalBytes, FreeBytes = p.Space.FreeBytes, FreePercent = Math.Round(p.Space.FreePercent, 1) },
            PendingBytes = p.PendingBytes,
            QueuedDeleteBytes = p.QueuedDeleteBytes,
            Blocked = p.Blocked,
            Active = p.Plan.Active,
            ShortfallBytes = p.Plan.ShortfallBytes,
            CapReached = p.Plan.CapReached,
            WouldAnnounce = p.Plan.WouldAnnounce.Select(Map).ToArray(),
            NextInLine = p.NextInLine.Select(Map).ToArray(),
            Excluded = p.Excluded.Select(Map).ToArray(),
            Pending = p.Pending.Select(n => Map(n, now, true, true)).ToArray(),
        };
    }

    /// <summary>
    /// Runs the nightly pass now: withdraws notices when space came back, deletes the titles whose date has come, announces more
    /// if space is still short. <c>confirm=true</c> goes past the nightly limits (titles and gigabytes).
    /// </summary>
    /// <param name="confirm">Go past the nightly limits.</param>
    /// <response code="200">Run finished.</response>
    /// <response code="409">Automatic pruning is not enabled.</response>
    /// <returns>What was done.</returns>
    [HttpPost("Run")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<JellyboostPruneRunResult>> Run([FromQuery] bool confirm = false)
    {
        var r = await _service.RunAsync(confirm, HttpContext.RequestAborted).ConfigureAwait(false);
        if (!r.Ran)
        {
            return Conflict("Automatic pruning is not enabled.");
        }

        return new JellyboostPruneRunResult
        {
            Ran = r.Ran,
            Blocked = r.Blocked,
            Announced = r.Announced,
            Withdrawn = r.Withdrawn,
            Pruned = r.Pruned,
            Postponed = r.Postponed,
            WaitingForConfirmation = r.WaitingForConfirmation,
            FreedBytes = r.FreedBytes,
            CapReached = r.CapReached,
        };
    }

    /// <summary>Gets the audit log: every notice with what became of it (pruned, kept, withdrawn), newest first.</summary>
    /// <param name="limit">The most entries to return.</param>
    /// <response code="200">Log returned.</response>
    /// <returns>The notices.</returns>
    [HttpGet("Log")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<JellyboostPruneNotice[]>> GetLog([FromQuery] int limit = 200)
    {
        var now = DateTime.UtcNow;
        var log = await _service.GetLogAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return log.Take(Math.Clamp(limit, 1, 1000)).Select(n => Map(n, now, true, true)).ToArray();
    }

    private static JellyboostPruneUnit Map(PruneUnit u) => new()
    {
        Kind = u.Kind,
        ItemId = u.ItemId,
        SeriesId = u.SeriesId,
        Title = u.Title,
        Bytes = u.Bytes,
        AddedAt = u.AddedAt,
        LastPlayedAt = u.LastPlayedAt,
        Tier = u.Tier,
        Reason = u.Reason,
        Detail = u.Detail,
    };

    private JellyboostPruneNotice Map(PruneNotice n, DateTime now, bool canKeep, bool admin) => new()
    {
        SeriesName = n.Kind == "season" ? (_libraryManager.GetItemById(n.ItemId) as Season)?.SeriesName : null,
        SeasonNumber = n.Kind == "season" ? (_libraryManager.GetItemById(n.ItemId) as Season)?.IndexNumber : null,
        Id = n.Id,
        Kind = n.Kind,
        ItemId = n.ItemId,
        SeriesId = n.SeriesId,
        Title = n.Title,
        Bytes = n.Bytes,
        AnnouncedAt = n.AnnouncedAt,
        PruneAt = n.PruneAt,
        DaysLeft = PruneService.DaysLeft(n.PruneAt, now),
        State = n.State,
        CanKeep = canKeep && n.State == PruneNotice.Pending,
        ResolvedAt = n.ResolvedAt,
        ReplacesNoticeId = n.ReplacesNoticeId,
        ResolvedByName = admin ? n.ResolvedByName : null,
        Reason = admin ? n.Reason : null,
        Note = admin ? n.Note : null,
        FreedBytes = admin ? n.FreedBytes : 0,
    };
}
