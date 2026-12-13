using System.Net.Mime;
using System.Text.RegularExpressions;
using Jellyboost.Abstractions;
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
/// Discover can keep a title; the rest is for administrators. The notices a person sees carry titles in their metadata language
/// (<see cref="IUserItemNames"/>); the stored titles stay as announced, and the administrator's preview and log show those.
/// </summary>
[ApiController]
[Route("Jellyboost/Prune")]
[Authorize]
[Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
public partial class PruneController : ControllerBase
{
    private const string AdministratorRole = "Administrator";

    private readonly PruneService _service;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _users;
    private readonly IUserItemNames _names;

    /// <summary>Initializes a new instance of the <see cref="PruneController"/> class.</summary>
    /// <param name="service">The pruning service.</param>
    /// <param name="libraryManager">The library manager (names of seasons).</param>
    /// <param name="users">The user manager (what a user can see).</param>
    /// <param name="names">The names of items in each person's metadata language.</param>
    public PruneController(PruneService service, ILibraryManager libraryManager, IUserManager users, IUserItemNames names)
    {
        _users = users;
        _service = service;
        _libraryManager = libraryManager;
        _names = names;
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
        var forever = await _service.GetKeepForeverIdsAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return new JellyboostPruneNotices { CanKeep = canKeep, Notices = notices.Select(n => Localize(Map(n, now, canKeep, false, forever, userId), userId)).ToArray() };
    }

    /// <summary>
    /// Keeps a title: it stays, and the next candidate takes its place with a fresh countdown. A non-administrator is sent only the
    /// replacements they can see.
    /// </summary>
    /// <param name="noticeId">The notice.</param>
    /// <response code="200">Kept, or already kept (<c>alreadyKept</c> true: nothing changed, the notice still names the first keeper).</response>
    /// <response code="403">The user may not keep titles.</response>
    /// <response code="404">No such notice, or one for a title the user cannot see.</response>
    /// <response code="409">The notice is no longer pending (pruned, or withdrawn: space came back, or the title was kept forever).</response>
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

        // nobody keeps what they cannot see (an administrator sees everything); a notice no longer pending answers as it does to an administrator
        if (!await CanSeeNoticeAsync(noticeId, userId).ConfigureAwait(false))
        {
            return NotFound();
        }

        var result = await _service.KeepAsync(noticeId, userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var forever = await _service.GetKeepForeverIdsAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        return result.Outcome switch
        {
            "kept" or "already-kept" => new JellyboostPruneKeepResult
            {
                Kept = Localize(Map(result.Notice!, now, true, IsAdministrator, forever, userId), userId),
                AlreadyKept = result.Outcome == "already-kept",
                Replacements = MapVisible(result.Replacements, userId, now, forever),
            },
            "not-found" => NotFound(),
            _ => Conflict("The title is no longer leaving."),
        };
    }

    /// <summary>
    /// Undoes a keep: the title is announced again and the notices that replaced it are withdrawn. Only for a keep of the last 24 hours,
    /// and only by the person who kept it or an administrator.
    /// </summary>
    /// <param name="noticeId">The notice.</param>
    /// <response code="200">Undone.</response>
    /// <response code="403">The user may not keep titles.</response>
    /// <response code="404">No such notice, or one for a title the user cannot see.</response>
    /// <response code="409">The notice is not kept, was kept over 24 hours ago, or was kept by someone else.</response>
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

        if (!await CanSeeNoticeAsync(noticeId, userId).ConfigureAwait(false))
        {
            return NotFound();
        }

        var result = await _service.UndoKeepAsync(noticeId, IsAdministrator ? null : userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var forever = await _service.GetKeepForeverIdsAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return result.Outcome switch
        {
            "undone" => Localize(Map(result.Notice!, DateTime.UtcNow, true, IsAdministrator, forever, userId), userId),
            "not-found" => NotFound(),
            _ => Conflict("This title was not kept recently."),
        };
    }

    /// <summary>Gets where a title stands with "Keep forever" (a movie, a series, a season, or an episode, which answers for its season).</summary>
    /// <param name="itemId">The title.</param>
    /// <response code="200">State returned.</response>
    /// <response code="404">Not a movie, series, season or episode the user can see.</response>
    /// <returns>The state.</returns>
    [HttpGet("KeepForever/{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<JellyboostPruneKeepForeverState>> GetKeepForever([FromRoute] Guid itemId)
    {
        if (UserId is not { } userId)
        {
            return Forbid();
        }

        var state = await _service.GetKeepForeverStateAsync(itemId, HttpContext.RequestAborted).ConfigureAwait(false);
        if (state is null || !CanSee(state.Item, userId))
        {
            return NotFound();
        }

        return MapState(state, userId, []);
    }

    /// <summary>The most titles one batch read answers for.</summary>
    internal const int MaxKeepForeverBatch = 500;

    /// <summary>Gets where many titles stand with "Keep forever" in one request (cards and lists). Titles the user cannot see, episodes and unknown ids are left out.</summary>
    /// <param name="request">The titles.</param>
    /// <response code="200">States returned.</response>
    /// <response code="400">Too many titles.</response>
    /// <returns>Whether the user may change it, whether pruning is on, and the state of each title.</returns>
    [HttpPost("KeepForever/States")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<JellyboostPruneKeepForeverStates>> GetKeepForeverStates([FromBody] JellyboostPruneKeepForeverStatesRequest request)
    {
        if (UserId is not { } userId)
        {
            return Forbid();
        }

        if (request.ItemIds.Length > MaxKeepForeverBatch)
        {
            return BadRequest($"At most {MaxKeepForeverBatch} titles at once.");
        }

        var states = await _service.GetKeepForeverStatesAsync(request.ItemIds, HttpContext.RequestAborted).ConfigureAwait(false);
        var user = IsAdministrator ? null : _users.GetUserById(userId);
        var result = new JellyboostPruneKeepForeverStates
        {
            CanChange = _service.CanKeep(userId, IsAdministrator),
            Enabled = _service.GetSettings().Enabled,
        };
        foreach (var (id, state) in states)
        {
            if (IsAdministrator || (user is not null && state.Item.IsVisibleStandalone(user)))
            {
                result.Kept[id.ToString("N", System.Globalization.CultureInfo.InvariantCulture)] = new JellyboostPruneKeepForeverFlag { Kept = state.Kept, Inherited = state.Inherited };
            }
        }

        return result;
    }

    /// <summary>
    /// Keeps a title forever: pruning never deletes it (a series: all its seasons, future ones too). Notices announced for it are
    /// withdrawn. A non-administrator is sent only the replacements they can see.
    /// </summary>
    /// <param name="itemId">The title.</param>
    /// <response code="200">Kept, or already kept (<c>alreadyKept</c> true: nothing changed, <c>keptByName</c> and <c>keptAt</c> name the first keeper).</response>
    /// <response code="403">The user may not keep titles.</response>
    /// <response code="404">Not a movie, series, season or episode the user can see.</response>
    /// <returns>The state, with the notices that took the place of those withdrawn.</returns>
    [HttpPost("KeepForever/{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<JellyboostPruneKeepForeverState>> SetKeepForever([FromRoute] Guid itemId)
    {
        if (UserId is not { } userId || !_service.CanKeep(userId, IsAdministrator))
        {
            return Forbid();
        }

        var current = await _service.GetKeepForeverStateAsync(itemId, HttpContext.RequestAborted).ConfigureAwait(false);
        if (current is null || !CanSee(current.Item, userId))
        {
            return NotFound();
        }

        var result = await _service.SetKeepForeverAsync(itemId, userId, HttpContext.RequestAborted).ConfigureAwait(false);
        if (result.State is null)
        {
            return NotFound();
        }

        var forever = await _service.GetKeepForeverIdsAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        var state = MapState(result.State, userId, MapVisible(result.Replacements, userId, DateTime.UtcNow, forever));
        state.AlreadyKept = result.Outcome == "already";
        return state;
    }

    /// <summary>
    /// Lets a title be pruned again. A season kept through its series is released by releasing the series. Anyone who may keep titles
    /// and can see this one may release it, whoever kept it: the flag protects the library, not one person's wish, and the
    /// administrators' list keeps who released it and when.
    /// </summary>
    /// <param name="itemId">The title.</param>
    /// <response code="200">Released.</response>
    /// <response code="403">The user may not keep titles.</response>
    /// <response code="404">Not a movie, series, season or episode the user can see.</response>
    /// <response code="409">The title is not kept, or only through its series.</response>
    /// <returns>The state.</returns>
    [HttpDelete("KeepForever/{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<JellyboostPruneKeepForeverState>> RemoveKeepForever([FromRoute] Guid itemId)
    {
        if (UserId is not { } userId || !_service.CanKeep(userId, IsAdministrator))
        {
            return Forbid();
        }

        var current = await _service.GetKeepForeverStateAsync(itemId, HttpContext.RequestAborted).ConfigureAwait(false);
        if (current is null)
        {
            // an administrator can still clear the flag of a title the library lost
            if (IsAdministrator && await _service.RemoveKeepForeverFlagAsync(itemId, userId, HttpContext.RequestAborted).ConfigureAwait(false))
            {
                return new JellyboostPruneKeepForeverState { ItemId = itemId, Enabled = _service.GetSettings().Enabled, CanChange = true };
            }

            return NotFound();
        }

        if (!CanSee(current.Item, userId))
        {
            return NotFound();
        }

        var result = await _service.RemoveKeepForeverAsync(itemId, userId, HttpContext.RequestAborted).ConfigureAwait(false);
        return result.Outcome switch
        {
            "removed" => MapState(result.State!, userId, []),
            "inherited" => Conflict("This season is kept forever with its series."),
            "not-kept" => Conflict("This title is not kept forever."),
            _ => NotFound(),
        };
    }

    /// <summary>Gets every title kept forever, and the ones released, newest change first.</summary>
    /// <response code="200">List returned.</response>
    /// <returns>The entries.</returns>
    [HttpGet("KeepForever")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<JellyboostPruneKeepForeverEntry[]>> GetKeepForeverList()
    {
        var all = await _service.GetKeepForeverAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return all.Select(k => new JellyboostPruneKeepForeverEntry
        {
            ItemId = k.ItemId,
            Kind = k.Kind,
            Title = k.Title,
            KeptByName = k.UserName,
            KeptAt = k.CreatedAt,
            Active = k.RemovedAt is null,
            RemovedByName = k.RemovedByName,
            RemovedAt = k.RemovedAt,
        }).ToArray();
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
        var forever = await _service.GetKeepForeverIdsAsync(HttpContext.RequestAborted).ConfigureAwait(false);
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
            Pending = p.Pending.Select(n => Map(n, now, true, true, forever)).ToArray(),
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
        var forever = await _service.GetKeepForeverIdsAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        var log = await _service.GetLogAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return log.Take(Math.Clamp(limit, 1, 1000)).Select(n => Map(n, now, true, true, forever)).ToArray();
    }

    /// <summary>The season part of a stored season title ("The Show S01" → " S01").</summary>
    [GeneratedRegex(@"\sS\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex SeasonSuffix();

    /// <summary>Puts a notice's title in the person's metadata language: a movie's own name, a season's series name with the season kept.</summary>
    private JellyboostPruneNotice Localize(JellyboostPruneNotice notice, Guid userId)
    {
        if (notice.Kind == "season")
        {
            if (notice.SeriesId is { } seriesId && _names.GetName(userId, seriesId) is { } series)
            {
                var suffix = SeasonSuffix().Match(notice.Title);
                notice.Title = suffix.Success ? series + suffix.Value : notice.Title;
                notice.SeriesName = notice.SeriesName is null ? null : series;
            }
        }
        else if (_names.GetName(userId, notice.ItemId) is { } name)
        {
            notice.Title = name;
        }

        return notice;
    }

    /// <summary>Whether the notice exists and, for a non-administrator, is for a title they can see (whatever the notice's state).</summary>
    private async Task<bool> CanSeeNoticeAsync(Guid noticeId, Guid userId)
    {
        var notice = await _service.GetNoticeAsync(noticeId, HttpContext.RequestAborted).ConfigureAwait(false);
        return notice is not null && (IsAdministrator || _service.FilterVisible(userId, [notice]).Count > 0);
    }

    /// <summary>Maps notices for the caller, leaving out for a non-administrator the ones for titles they cannot see.</summary>
    private JellyboostPruneNotice[] MapVisible(IEnumerable<PruneNotice> notices, Guid userId, DateTime now, HashSet<Guid> forever)
        => (IsAdministrator ? notices : _service.FilterVisible(userId, notices))
            .Select(n => Localize(Map(n, now, true, IsAdministrator, forever, userId), userId))
            .ToArray();

    private bool CanSee(MediaBrowser.Controller.Entities.BaseItem item, Guid userId)
        => IsAdministrator || (_users.GetUserById(userId) is { } user && item.IsVisibleStandalone(user));

    private JellyboostPruneKeepForeverState MapState(PruneKeepForeverState s, Guid userId, JellyboostPruneNotice[] replacements) => new()
    {
        ItemId = s.Item.Id,
        Kind = s.Kind,
        Enabled = _service.GetSettings().Enabled,
        Kept = s.Kept,
        Inherited = s.Inherited,
        CanChange = _service.CanKeep(userId, IsAdministrator),
        KeptByName = s.Flag?.UserName,
        KeptAt = s.Flag?.CreatedAt,
        KeptByYou = s.Flag is { } flag && flag.UserId.Equals(userId),
        Replacements = replacements,
    };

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

    private JellyboostPruneNotice Map(PruneNotice n, DateTime now, bool canKeep, bool admin, HashSet<Guid> forever, Guid? caller = null) => new()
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
        ResolvedByYou = caller is { } me && n.ResolvedBy is { } by && by.Equals(me),
        Reason = admin ? n.Reason : null,
        Note = admin ? n.Note : null,
        FreedBytes = admin ? n.FreedBytes : 0,
        KeptForever = forever.Contains(n.ItemId) || (n.SeriesId is { } sid && forever.Contains(sid)),
        CanKeepForever = canKeep && n.State == PruneNotice.Pending && !(forever.Contains(n.ItemId) || (n.SeriesId is { } sid2 && forever.Contains(sid2))),
    };
}
