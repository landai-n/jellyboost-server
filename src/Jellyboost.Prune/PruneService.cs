using Jellyboost.Abstractions;
using Jellyboost.Archive;
using Jellyboost.Data.Entities;
using Jellyboost.Prune.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Prune;

/// <summary>What the next pass would announce.</summary>
/// <param name="Active">Whether announcing is under way (space under the low mark, or notices pending).</param>
/// <param name="ShortfallBytes">How much more must be freed to reach the target, counting what is already announced.</param>
/// <param name="WouldAnnounce">The titles, in order.</param>
/// <param name="CapReached">True when the nightly limits stopped the list short of the target.</param>
public sealed record PrunePlan(bool Active, long ShortfallBytes, IReadOnlyList<PruneUnit> WouldAnnounce, bool CapReached);

/// <summary>The dry run: what is, and what would be announced.</summary>
/// <param name="Settings">The settings used.</param>
/// <param name="Space">STS and LTS together.</param>
/// <param name="PendingBytes">What the pending notices will free.</param>
/// <param name="QueuedDeleteBytes">What pruned LTS files still waiting for their delete will free.</param>
/// <param name="Blocked">Why a real run would do nothing right now, if so.</param>
/// <param name="Plan">The titles that would be announced.</param>
/// <param name="NextInLine">The candidates after those, in order.</param>
/// <param name="Excluded">The rest, with why.</param>
/// <param name="Pending">The notices now.</param>
public sealed record PrunePreview(
    PruneSettings Settings,
    PruneSpace Space,
    long PendingBytes,
    long QueuedDeleteBytes,
    string? Blocked,
    PrunePlan Plan,
    IReadOnlyList<PruneUnit> NextInLine,
    IReadOnlyList<PruneUnit> Excluded,
    IReadOnlyList<PruneNotice> Pending);

/// <summary>What a run did.</summary>
/// <param name="Ran">False when pruning is off.</param>
/// <param name="Blocked">Why nothing was done (<c>scan-running</c>, <c>library-unavailable</c>, <c>space-unknown</c>).</param>
/// <param name="Announced">Notices created.</param>
/// <param name="Withdrawn">Notices withdrawn (space recovered, somebody started watching).</param>
/// <param name="Pruned">Titles deleted.</param>
/// <param name="Postponed">Titles that could not be deleted yet (jellyboost-grab is down...).</param>
/// <param name="WaitingForConfirmation">Titles due but held back by the nightly limits until an administrator confirms.</param>
/// <param name="FreedBytes">Bytes deleted.</param>
/// <param name="CapReached">True when the nightly limits cut the announcements short.</param>
public sealed record PruneRunResult(bool Ran, string? Blocked, int Announced, int Withdrawn, int Pruned, int Postponed, int WaitingForConfirmation, long FreedBytes, bool CapReached);

/// <summary>The outcome of keeping a title.</summary>
/// <param name="Outcome"><c>kept</c>, <c>already-kept</c>, <c>not-found</c> or <c>not-pending</c>.</param>
/// <param name="Notice">The notice as it is now.</param>
/// <param name="Replacements">The notices announced to free the same space.</param>
public sealed record PruneKeepResult(string Outcome, PruneNotice? Notice, IReadOnlyList<PruneNotice> Replacements);

/// <summary>Where a title stands with "Keep forever".</summary>
/// <param name="Item">The title the flag lives on: the movie, the series or the season (an episode resolves to its season).</param>
/// <param name="Kind"><c>movie</c>, <c>series</c> or <c>season</c>.</param>
/// <param name="Kept">True when pruning will never delete it, whether flagged itself or through its series.</param>
/// <param name="Inherited">True when only the series is flagged (a season then cannot be released on its own).</param>
/// <param name="Flag">The flag that protects it (its own, or the series').</param>
public sealed record PruneKeepForeverState(BaseItem Item, string Kind, bool Kept, bool Inherited, PruneKeepForever? Flag);

/// <summary>Where a movie, series or season stands with "Keep forever" (the batch read).</summary>
/// <param name="Item">The title.</param>
/// <param name="Kept">True when pruning will never delete it.</param>
/// <param name="Inherited">True when only the series is flagged.</param>
public sealed record PruneKeepForeverBatchState(BaseItem Item, bool Kept, bool Inherited);

/// <summary>The outcome of changing "Keep forever".</summary>
/// <param name="Outcome"><c>set</c>, <c>already</c>, <c>removed</c>, <c>not-kept</c>, <c>inherited</c> or <c>not-found</c>.</param>
/// <param name="State">The state afterwards.</param>
/// <param name="Replacements">The notices announced in place of those withdrawn.</param>
public sealed record PruneKeepForeverResult(string Outcome, PruneKeepForeverState? State, IReadOnlyList<PruneNotice> Replacements);

/// <summary>
/// The automatic pruning. When total free space (STS plus LTS) drops under the low mark it announces the oldest, least watched
/// titles nobody cares about; a week later it deletes them unless somebody kept them or space came back.
/// </summary>
public sealed class PruneService : IDisposable
{
    private static readonly TimeSpan Night = TimeSpan.FromHours(24);

    private readonly IServerConfigurationManager _config;
    private readonly ILibraryManager _libraryManager;
    private readonly ArchiveInventory _inventory;
    private readonly PruneNoticeStore _notices;
    private readonly PruneKeepForeverStore _keepForever;
    private readonly PruneCandidateFinder _finder;
    private readonly PruneExecutor _executor;
    private readonly PruneSpaceReader _space;
    private readonly IUserManager _users;
    private readonly IDiscoverRequestRights? _rights;
    private readonly ILogger<PruneService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Initializes a new instance of the <see cref="PruneService"/> class.</summary>
    /// <param name="config">The server configuration.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="inventory">The inventory (queued LTS deletes).</param>
    /// <param name="notices">The notice store.</param>
    /// <param name="keepForever">The titles kept forever.</param>
    /// <param name="finder">The candidate finder.</param>
    /// <param name="executor">The executor.</param>
    /// <param name="space">The free-space reader.</param>
    /// <param name="users">The user manager.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="rights">Who may request in Discover; without it only administrators may keep a title.</param>
    public PruneService(
        IServerConfigurationManager config,
        ILibraryManager libraryManager,
        ArchiveInventory inventory,
        PruneNoticeStore notices,
        PruneKeepForeverStore keepForever,
        PruneCandidateFinder finder,
        PruneExecutor executor,
        PruneSpaceReader space,
        IUserManager users,
        ILogger<PruneService> logger,
        IDiscoverRequestRights? rights = null)
    {
        _config = config;
        _libraryManager = libraryManager;
        _inventory = inventory;
        _notices = notices;
        _keepForever = keepForever;
        _finder = finder;
        _executor = executor;
        _space = space;
        _users = users;
        _rights = rights;
        _logger = logger;
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>Gets the settings as configured right now.</summary>
    /// <returns>The settings.</returns>
    public PruneSettings GetSettings() => PruneSettings.From(_config.GetConfiguration<JellyboostPruneConfiguration>(JellyboostPruneConfiguration.Key));

    /// <summary>Gets the days left before a notice's date, rounded up: 0 = today, 1 = tomorrow.</summary>
    /// <param name="pruneAt">The date (UTC).</param>
    /// <param name="now">The current time (UTC).</param>
    /// <returns>The days.</returns>
    public static int DaysLeft(DateTime pruneAt, DateTime now) => Math.Max(0, (int)Math.Ceiling((pruneAt - now - TimeSpan.FromMinutes(1)).TotalDays)); // a minute of slack: a fresh 7-day notice reads 7

    /// <summary>Gets a value indicating whether a user may keep titles: administrators and the people who may request in Discover.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="isAdministrator">Whether the user is an administrator.</param>
    /// <returns>True when allowed.</returns>
    public bool CanKeep(Guid userId, bool isAdministrator) => isAdministrator || _rights?.CanRequest(userId) == true;

    // ---------------------------------------------------------------- what people see

    /// <summary>Gets the notices a user may see: pending, for titles the user can see (library access and parental rating).</summary>
    /// <param name="userId">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The notices, soonest first.</returns>
    public async Task<IReadOnlyList<PruneNotice>> GetVisibleNoticesAsync(Guid userId, CancellationToken ct)
    {
        var user = _users.GetUserById(userId);
        if (user is null)
        {
            return [];
        }

        return (await _notices.PendingAsync(ct).ConfigureAwait(false))
            .Where(n => IsVisible(n, user))
            .ToArray();
    }

    /// <summary>
    /// Keeps the notices a user may see, whatever their state: those for titles the user can see (library access and parental rating),
    /// the rule of <see cref="GetVisibleNoticesAsync"/>. Every notice a non-administrator is sent goes through it.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="notices">The notices.</param>
    /// <returns>The notices the user may see, in the same order; none when the user does not exist.</returns>
    public IReadOnlyList<PruneNotice> FilterVisible(Guid userId, IEnumerable<PruneNotice> notices)
    {
        var user = _users.GetUserById(userId);
        return user is null ? [] : notices.Where(n => IsVisible(n, user)).ToArray();
    }

    /// <summary>Gets one notice, whatever its state.</summary>
    /// <param name="noticeId">The notice.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The notice, or null when there is none.</returns>
    public Task<PruneNotice?> GetNoticeAsync(Guid noticeId, CancellationToken ct) => _notices.GetAsync(noticeId, ct);

    private bool IsVisible(PruneNotice notice, Jellyfin.Database.Implementations.Entities.User user)
        => _libraryManager.GetItemById(notice.ItemId) is { } item && item.IsVisibleStandalone(user);

    /// <summary>Gets every notice, newest first (the audit log).</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The notices.</returns>
    public Task<IReadOnlyList<PruneNotice>> GetLogAsync(CancellationToken ct) => _notices.AllAsync(ct);

    // ---------------------------------------------------------------- preview

    /// <summary>The dry run: what would be announced now. Works whether or not pruning is enabled; changes nothing.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="at">The current time (UTC); tests pass their own.</param>
    /// <returns>The preview.</returns>
    public async Task<PrunePreview> PreviewAsync(CancellationToken ct, DateTime? at = null)
    {
        var now = at ?? DateTime.UtcNow;
        var settings = GetSettings();
        var space = _space.Read();
        var queued = await QueuedDeleteBytesAsync(ct).ConfigureAwait(false);
        var pending = await _notices.PendingAsync(ct).ConfigureAwait(false);
        var eval = await _finder.EvaluateAsync(settings, now, ct).ConfigureAwait(false);
        var all = await _notices.AllAsync(ct).ConfigureAwait(false);
        var plan = space.Known
            ? BuildPlan(settings, space, queued, pending, eval, all, now, false, false, false)
            : new PrunePlan(false, 0, [], false);
        var next = eval.Candidates.Where(c => pending.All(n => n.ItemId != c.ItemId) && plan.WouldAnnounce.All(w => w.ItemId != c.ItemId)).Take(20).ToArray();
        return new PrunePreview(settings, space, pending.Sum(n => n.Bytes), queued, Blocked(space), plan, next, eval.Excluded.OrderBy(u => u.Title, StringComparer.Ordinal).ToArray(), pending);
    }

    // ---------------------------------------------------------------- the nightly run

    /// <summary>
    /// The nightly pass: withdraws notices when space came back, deletes the titles whose date has come (after checking every rule
    /// again), then announces more if space is still short. Does nothing while pruning is off, a library scan runs, a library
    /// folder looks unmounted or the free space cannot be read.
    /// </summary>
    /// <param name="confirm">True when an administrator confirmed going past the nightly limits.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="at">The current time (UTC); tests pass their own.</param>
    /// <returns>What was done.</returns>
    public async Task<PruneRunResult> RunAsync(bool confirm, CancellationToken ct, DateTime? at = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = GetSettings();
            var now = at ?? DateTime.UtcNow;
            if (!settings.Enabled)
            {
                // switched off with titles announced: nobody should keep counting down to something that will not happen
                var withdrawnOff = 0;
                foreach (var notice in await _notices.PendingAsync(ct).ConfigureAwait(false))
                {
                    await WithdrawAsync(notice, "disabled", now, ct).ConfigureAwait(false);
                    withdrawnOff++;
                }

                return new PruneRunResult(false, null, 0, withdrawnOff, 0, 0, 0, 0, false);
            }

            if (_libraryManager.IsScanRunning)
            {
                return Blocked("scan-running");
            }

            if (!ArchiveLibraryRoots.AllAvailable(_libraryManager))
            {
                _logger.LogWarning("Pruning does nothing: a library folder looks unmounted or empty");
                return Blocked("library-unavailable");
            }

            var space = _space.Read();
            if (!space.Known)
            {
                return Blocked("space-unknown");
            }

            var withdrawn = 0;
            var pending = await _notices.PendingAsync(ct).ConfigureAwait(false);
            var queued = await QueuedDeleteBytesAsync(ct).ConfigureAwait(false);
            if (pending.Count > 0 && space.FreeBytes + queued >= TargetBytes(settings, space))
            {
                foreach (var notice in pending)
                {
                    await WithdrawAsync(notice, "space-recovered", now, ct).ConfigureAwait(false);
                    withdrawn++;
                }

                pending = [];
            }

            var pruned = 0;
            var postponed = 0;
            var waiting = 0;
            long freed = 0;
            var due = pending.Where(n => n.PruneAt <= now).ToList();
            if (due.Count > 0)
            {
                var eval = await _finder.EvaluateAsync(settings, now, ct).ConfigureAwait(false);
                var all = await _notices.AllAsync(ct).ConfigureAwait(false);
                var recent = all.Where(n => n.State == PruneNotice.Pruned && n.ResolvedAt > now - Night).ToList();
                var titles = recent.Count;
                var bytes = recent.Sum(n => n.FreedBytes);
                foreach (var notice in due)
                {
                    // every rule again: somebody may have favourited it, started it or requested it since the announcement
                    var unit = eval.Find(notice.ItemId);
                    if (unit is null)
                    {
                        await WithdrawAsync(notice, "gone", now, ct).ConfigureAwait(false);
                        withdrawn++;
                        continue;
                    }

                    if (unit.Reason is not null and not ("moving" or "job-active"))
                    {
                        await WithdrawAsync(notice, unit.Reason, now, ct).ConfigureAwait(false);
                        withdrawn++;
                        continue;
                    }

                    if (!confirm && (titles >= settings.MaxTitles || bytes + notice.Bytes > settings.MaxBytes))
                    {
                        waiting++;
                        await _notices.UpdateAsync(notice.Id, n => n.Note = "daily-limit", ct).ConfigureAwait(false);
                        continue;
                    }

                    var outcome = await _executor.PruneAsync(notice, ct).ConfigureAwait(false);
                    switch (outcome.Kind)
                    {
                        case PruneOutcomeKind.Pruned:
                            await _notices.UpdateAsync(
                                notice.Id,
                                n =>
                                {
                                    n.State = PruneNotice.Pruned;
                                    n.ResolvedAt = now;
                                    n.FreedBytes = outcome.FreedBytes;
                                    n.Note = null;
                                },
                                ct).ConfigureAwait(false);
                            pruned++;
                            titles++;
                            bytes += outcome.FreedBytes;
                            freed += outcome.FreedBytes;
                            _logger.LogInformation("Pruned {Title}: {Bytes} bytes", notice.Title, outcome.FreedBytes);
                            break;
                        case PruneOutcomeKind.Gone:
                            await WithdrawAsync(notice, "gone", now, ct).ConfigureAwait(false);
                            withdrawn++;
                            break;
                        default:
                            postponed++;
                            await _notices.UpdateAsync(notice.Id, n => n.Note = outcome.Reason, ct).ConfigureAwait(false);
                            _logger.LogInformation("Pruning {Title} postponed: {Reason}", notice.Title, outcome.Reason);
                            break;
                    }

                    if (outcome is { Kind: PruneOutcomeKind.Postponed, Reason: "grab-unreachable" })
                    {
                        break; // every other title would meet the same closed door
                    }
                }
            }

            var announced = 0;
            var capped = false;
            if (_space.Read() is { Known: true } fresh)
            {
                var plan = await PlanAsync(settings, fresh, now, false, confirm, null, ct).ConfigureAwait(false);
                announced = plan.Created.Count;
                capped = plan.CapReached;
            }

            return new PruneRunResult(true, null, announced, withdrawn, pruned, postponed, waiting, freed, capped);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- keep

    /// <summary>
    /// Keeps a title: the notice becomes <c>kept</c> and the next candidate takes its place, with a full notice of its own.
    /// The caller checks the right to keep.
    /// </summary>
    /// <param name="noticeId">The notice.</param>
    /// <param name="userId">Who keeps it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="at">The current time (UTC); tests pass their own.</param>
    /// <returns>The result.</returns>
    public async Task<PruneKeepResult> KeepAsync(Guid noticeId, Guid userId, CancellationToken ct, DateTime? at = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = at ?? DateTime.UtcNow;
            var notice = await _notices.GetAsync(noticeId, ct).ConfigureAwait(false);
            if (notice is null)
            {
                return new PruneKeepResult("not-found", null, []);
            }

            if (notice.State == PruneNotice.Kept)
            {
                return new PruneKeepResult("already-kept", notice, []);
            }

            if (notice.State != PruneNotice.Pending)
            {
                return new PruneKeepResult("not-pending", notice, []);
            }

            var name = _users.GetUserById(userId)?.Username;
            notice = (await _notices.UpdateAsync(
                noticeId,
                n =>
                {
                    n.State = PruneNotice.Kept;
                    n.ResolvedAt = now;
                    n.ResolvedBy = userId;
                    n.ResolvedByName = name;
                    n.Note = null;
                },
                ct).ConfigureAwait(false))!;

            var settings = GetSettings();
            var replacements = new List<PruneNotice>();
            if (settings.Enabled && _space.Read() is { Known: true } space)
            {
                replacements.AddRange((await PlanAsync(settings, space, now, true, false, noticeId, ct).ConfigureAwait(false)).Created);
            }

            return new PruneKeepResult("kept", notice, replacements);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Undoes a keep (a misclick) for whoever kept it: the title is announced again and the notices that replaced it are withdrawn.</summary>
    /// <param name="noticeId">The kept notice.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="at">The current time (UTC); tests pass their own.</param>
    /// <returns>The notice as it is now, or null when it does not exist; <see cref="PruneKeepResult.Outcome"/> is <c>not-kept</c> when there is nothing to undo.</returns>
    public Task<PruneKeepResult> UndoKeepAsync(Guid noticeId, CancellationToken ct, DateTime? at = null)
        => UndoKeepAsync(noticeId, null, ct, at);

    /// <summary>
    /// Undoes a keep (a misclick): the title is announced again and the notices that replaced it are withdrawn. Only the person who
    /// kept it may undo it, unless <paramref name="userId"/> is null (an administrator: anyone's keep).
    /// </summary>
    /// <param name="noticeId">The kept notice.</param>
    /// <param name="userId">Who undoes it; null for an administrator, who may undo anyone's keep.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="at">The current time (UTC); tests pass their own.</param>
    /// <returns>
    /// The notice as it is now, or null when it does not exist; <see cref="PruneKeepResult.Outcome"/> is <c>undone</c>, <c>not-found</c>,
    /// <c>not-kept</c> when there is nothing to undo (not kept, or kept over 24 hours ago), or <c>not-keeper</c> when someone else kept it.
    /// </returns>
    public async Task<PruneKeepResult> UndoKeepAsync(Guid noticeId, Guid? userId, CancellationToken ct, DateTime? at = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = at ?? DateTime.UtcNow;
            var notice = await _notices.GetAsync(noticeId, ct).ConfigureAwait(false);
            if (notice is null)
            {
                return new PruneKeepResult("not-found", null, []);
            }

            if (notice.State != PruneNotice.Kept || notice.ResolvedAt < now - Night)
            {
                return new PruneKeepResult("not-kept", notice, []);
            }

            if (userId is { } caller && !(notice.ResolvedBy is { } keeper && keeper.Equals(caller)))
            {
                return new PruneKeepResult("not-keeper", notice, []);
            }

            foreach (var replacement in (await _notices.PendingAsync(ct).ConfigureAwait(false)).Where(n => n.ReplacesNoticeId == noticeId))
            {
                await WithdrawAsync(replacement, "keep-undone", now, ct).ConfigureAwait(false);
            }

            var minimum = now.AddDays(1);
            notice = (await _notices.UpdateAsync(
                noticeId,
                n =>
                {
                    n.State = PruneNotice.Pending;
                    n.ResolvedAt = null;
                    n.ResolvedBy = null;
                    n.ResolvedByName = null;
                    n.Reason = null;
                    n.PruneAt = n.PruneAt < minimum ? minimum : n.PruneAt;
                },
                ct).ConfigureAwait(false))!;
            return new PruneKeepResult("undone", notice, []);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- keep forever

    /// <summary>Gets every "Keep forever" row, newest change first: kept now, and released (the history).</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The flags.</returns>
    public Task<IReadOnlyList<PruneKeepForever>> GetKeepForeverAsync(CancellationToken ct) => _keepForever.AllAsync(ct);

    /// <summary>Gets the ids of the titles kept now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The ids.</returns>
    public async Task<HashSet<Guid>> GetKeepForeverIdsAsync(CancellationToken ct)
        => (await _keepForever.ActiveAsync(ct).ConfigureAwait(false)).Select(k => k.ItemId).ToHashSet();

    /// <summary>Finds where a movie, series, season or episode stands with "Keep forever" (an episode answers for its season).</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The state, or null when the item is not a movie, a series, a season or an episode of the library.</returns>
    public async Task<PruneKeepForeverState?> GetKeepForeverStateAsync(Guid itemId, CancellationToken ct)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is Episode episode)
        {
            item = _libraryManager.GetItemById(episode.SeasonId);
        }

        var kind = item switch
        {
            Movie => "movie",
            Series => "series",
            Season => "season",
            _ => null,
        };
        if (item is null || kind is null)
        {
            return null;
        }

        var own = await _keepForever.GetAsync(item.Id, ct).ConfigureAwait(false);
        if (own is not null)
        {
            return new PruneKeepForeverState(item, kind, true, false, own);
        }

        if (item is Season season && season.SeriesId != Guid.Empty && await _keepForever.GetAsync(season.SeriesId, ct).ConfigureAwait(false) is { } seriesFlag)
        {
            return new PruneKeepForeverState(item, kind, true, true, seriesFlag);
        }

        return new PruneKeepForeverState(item, kind, false, false, null);
    }

    /// <summary>Finds where many movies, series and seasons stand with "Keep forever", reading the flags once. Other ids (episodes, unknown) are left out.</summary>
    /// <param name="itemIds">The ids.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The states by item id.</returns>
    public async Task<IReadOnlyDictionary<Guid, PruneKeepForeverBatchState>> GetKeepForeverStatesAsync(IEnumerable<Guid> itemIds, CancellationToken ct)
    {
        var forever = await GetKeepForeverIdsAsync(ct).ConfigureAwait(false);
        var result = new Dictionary<Guid, PruneKeepForeverBatchState>();
        foreach (var id in itemIds.Distinct())
        {
            var item = _libraryManager.GetItemById(id);
            if (item is not (Movie or Series or Season))
            {
                continue;
            }

            var own = forever.Contains(item.Id);
            var inherited = !own && item is Season season && season.SeriesId != Guid.Empty && forever.Contains(season.SeriesId);
            result[id] = new PruneKeepForeverBatchState(item, own || inherited, inherited);
        }

        return result;
    }

    /// <summary>
    /// Keeps a title forever: pruning never deletes it (archiving still may move it). Notices already announced for it (a series: for
    /// any of its seasons) are withdrawn and the next candidates take their place at once. The caller checks the right.
    /// </summary>
    /// <param name="itemId">The movie, series, season or episode.</param>
    /// <param name="userId">Who keeps it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="at">The current time (UTC); tests pass their own.</param>
    /// <returns>The result.</returns>
    public async Task<PruneKeepForeverResult> SetKeepForeverAsync(Guid itemId, Guid userId, CancellationToken ct, DateTime? at = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = at ?? DateTime.UtcNow;
            var state = await GetKeepForeverStateAsync(itemId, ct).ConfigureAwait(false);
            if (state is null)
            {
                return new PruneKeepForeverResult("not-found", null, []);
            }

            if (state.Kept)
            {
                return new PruneKeepForeverResult("already", state, []);
            }

            var name = _users.GetUserById(userId)?.Username;
            var title = state.Item is Season season ? $"{season.SeriesName} S{season.IndexNumber ?? 0:00}" : state.Item.Name;
            await _keepForever.AddAsync(
                new PruneKeepForever { ItemId = state.Item.Id, Kind = state.Kind, Title = title, UserId = userId, UserName = name, CreatedAt = now },
                ct).ConfigureAwait(false);

            // the countdowns of what it covers stop now
            var covered = (await _notices.PendingAsync(ct).ConfigureAwait(false))
                .Where(n => n.ItemId == state.Item.Id || (state.Kind == "series" && n.SeriesId == state.Item.Id))
                .ToList();
            foreach (var notice in covered)
            {
                await _notices.UpdateAsync(
                    notice.Id,
                    n =>
                    {
                        n.State = PruneNotice.CancelledBySystem;
                        n.ResolvedAt = now;
                        n.ResolvedBy = userId;
                        n.ResolvedByName = name;
                        n.Reason = "kept-forever";
                        n.Note = null;
                    },
                    ct).ConfigureAwait(false);
            }

            var replacements = new List<PruneNotice>();
            var settings = GetSettings();
            if (covered.Count > 0 && settings.Enabled && _space.Read() is { Known: true } space)
            {
                replacements.AddRange((await PlanAsync(settings, space, now, true, false, covered[0].Id, ct).ConfigureAwait(false)).Created);
            }

            return new PruneKeepForeverResult("set", await GetKeepForeverStateAsync(itemId, ct).ConfigureAwait(false), replacements);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Lets a title be pruned again. Nothing is announced at once: the next pass decides.</summary>
    /// <param name="itemId">The movie, series, season or episode.</param>
    /// <param name="userId">Who releases it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="at">The current time (UTC); tests pass their own.</param>
    /// <returns>The result; <c>inherited</c> when only the series is kept (release the series), <c>not-kept</c> when nothing was set.</returns>
    public async Task<PruneKeepForeverResult> RemoveKeepForeverAsync(Guid itemId, Guid userId, CancellationToken ct, DateTime? at = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await GetKeepForeverStateAsync(itemId, ct).ConfigureAwait(false);
            if (state is null)
            {
                return new PruneKeepForeverResult("not-found", null, []);
            }

            if (!state.Kept)
            {
                return new PruneKeepForeverResult("not-kept", state, []);
            }

            if (state.Inherited)
            {
                return new PruneKeepForeverResult("inherited", state, []);
            }

            await _keepForever.RemoveAsync(state.Item.Id, userId, _users.GetUserById(userId)?.Username, at ?? DateTime.UtcNow, ct).ConfigureAwait(false);
            return new PruneKeepForeverResult("removed", await GetKeepForeverStateAsync(itemId, ct).ConfigureAwait(false), []);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Removes a flag by its id, even when the title is no longer in the library (administrators clean up).</summary>
    /// <param name="itemId">The flagged movie, series or season.</param>
    /// <param name="userId">Who releases it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True when a flag was removed.</returns>
    public async Task<bool> RemoveKeepForeverFlagAsync(Guid itemId, Guid userId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _keepForever.RemoveAsync(itemId, userId, _users.GetUserById(userId)?.Username, DateTime.UtcNow, ct).ConfigureAwait(false) is not null;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- internals

    private PruneRunResult Blocked(string reason) => new(true, reason, 0, 0, 0, 0, 0, 0, false);

    private string? Blocked(PruneSpace space)
    {
        if (_libraryManager.IsScanRunning)
        {
            return "scan-running";
        }

        if (!ArchiveLibraryRoots.AllAvailable(_libraryManager))
        {
            return "library-unavailable";
        }

        return space.Known ? null : "space-unknown";
    }

    private static long TargetBytes(PruneSettings settings, PruneSpace space) => space.TotalBytes / 100 * settings.TargetPercent;

    private async Task<long> QueuedDeleteBytesAsync(CancellationToken ct)
        => (await _inventory.GetPendingLtsDeletesAsync(ct).ConfigureAwait(false)).Where(r => r.Reason == "pruned").Sum(r => r.Bytes);

    private Task WithdrawAsync(PruneNotice notice, string reason, DateTime now, CancellationToken ct)
        => _notices.UpdateAsync(
            notice.Id,
            n =>
            {
                n.State = PruneNotice.CancelledBySystem;
                n.ResolvedAt = now;
                n.Reason = reason;
                n.Note = null;
            },
            ct);

    private sealed record Planned(IReadOnlyList<PruneNotice> Created, bool CapReached);

    private async Task<Planned> PlanAsync(PruneSettings settings, PruneSpace space, DateTime now, bool force, bool confirm, Guid? replaces, CancellationToken ct)
    {
        var queued = await QueuedDeleteBytesAsync(ct).ConfigureAwait(false);
        var pending = await _notices.PendingAsync(ct).ConfigureAwait(false);
        var all = await _notices.AllAsync(ct).ConfigureAwait(false);
        var eval = await _finder.EvaluateAsync(settings, now, ct).ConfigureAwait(false);
        var plan = BuildPlan(settings, space, queued, pending, eval, all, now, force, confirm, replaces is not null);
        var created = plan.WouldAnnounce.Select(u => new PruneNotice
        {
            Id = Guid.NewGuid(),
            Kind = u.Kind,
            ItemId = u.ItemId,
            SeriesId = u.SeriesId,
            Title = u.Title,
            Bytes = u.Bytes,
            AnnouncedAt = now,
            PruneAt = now.AddDays(settings.NoticeDays), // always the full notice, whatever happened before
            State = PruneNotice.Pending,
            ReplacesNoticeId = replaces,
        }).ToList();
        if (created.Count > 0)
        {
            await _notices.AddAsync(created, ct).ConfigureAwait(false);
            _logger.LogInformation("Pruning announced {Count} title(s), {Bytes} bytes", created.Count, created.Sum(n => n.Bytes));
        }

        return new Planned(created, plan.CapReached);
    }

    private PrunePlan BuildPlan(
        PruneSettings settings,
        PruneSpace space,
        long queuedDeleteBytes,
        IReadOnlyList<PruneNotice> pending,
        PruneEvaluation eval,
        IReadOnlyList<PruneNotice> all,
        DateTime now,
        bool force,
        bool confirm,
        bool replacement)
    {
        // what pending notices and queued LTS deletes will free counts as freed, so a second pass does not pile on
        var free = space.FreeBytes + queuedDeleteBytes;
        var pendingBytes = pending.Sum(n => n.Bytes);
        var low = free * 100.0 / Math.Max(1, space.TotalBytes) < settings.LowPercent;
        var shortfall = TargetBytes(settings, space) - (free + pendingBytes);
        if (!(low || pending.Count > 0 || force) || shortfall <= 0)
        {
            return new PrunePlan(low || pending.Count > 0 || force, Math.Max(0, shortfall), [], false);
        }

        // a replacement for a kept title is not a new title: only fresh announcements count against the nightly limits
        var tonight = all.Where(n => n.ReplacesNoticeId is null && n.AnnouncedAt > now - Night).ToList();
        var titles = tonight.Count;
        var bytes = tonight.Sum(n => n.Bytes);
        var chosen = new List<PruneUnit>();
        var capped = false;
        var open = pending.Select(n => n.ItemId).ToHashSet();
        foreach (var candidate in eval.Candidates)
        {
            if (shortfall <= 0)
            {
                break;
            }

            if (candidate.Bytes <= 0 || open.Contains(candidate.ItemId))
            {
                continue;
            }

            if (!confirm && !replacement)
            {
                if (titles >= settings.MaxTitles)
                {
                    capped = true;
                    break;
                }

                if (bytes + candidate.Bytes > settings.MaxBytes)
                {
                    capped = true;
                    continue;
                }
            }

            chosen.Add(candidate);
            titles++;
            bytes += candidate.Bytes;
            shortfall -= candidate.Bytes;
        }

        return new PrunePlan(true, Math.Max(0, shortfall), chosen, capped && shortfall > 0);
    }
}
