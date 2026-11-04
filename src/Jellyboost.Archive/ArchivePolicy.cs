using Jellyboost.Abstractions;
using Jellyboost.Archive.Configuration;
using Jellyboost.Data.Entities;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Querying;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>A movie or a season the policy looked at.</summary>
/// <param name="Kind"><c>movie</c> or <c>season</c>.</param>
/// <param name="ItemId">The movie or the season.</param>
/// <param name="SeriesId">The series of a season.</param>
/// <param name="Title">Display title.</param>
/// <param name="Files">The files that would be archived (those on STS and not moving); empty for units never queued.</param>
/// <param name="Bytes">Their size.</param>
/// <param name="AddedAt">When it was added (a season: its newest episode), UTC.</param>
/// <param name="LastPlayedAt">The latest play by anyone, UTC.</param>
/// <param name="LastAccessAt">The latest read from the archive or restore of one of its files, UTC.</param>
/// <param name="Reason">For a candidate never-played or idle; for an excluded unit why it is left alone.</param>
/// <param name="Detail">More on the reason (a user name, a number of days).</param>
public sealed record PolicyUnit(
    string Kind,
    Guid ItemId,
    Guid? SeriesId,
    string Title,
    IReadOnlyList<PlannedFile> Files,
    long Bytes,
    DateTime AddedAt,
    DateTime? LastPlayedAt,
    DateTime? LastAccessAt,
    string Reason,
    string? Detail);

/// <summary>What one pass of the policy decided.</summary>
/// <param name="Settings">The settings used.</param>
/// <param name="At">When it was evaluated (UTC).</param>
/// <param name="Candidates">What a run would archive now.</param>
/// <param name="Excluded">Everything else that was looked at, with why.</param>
/// <param name="AlreadyArchived">Units entirely on LTS (not listed).</param>
public sealed record PolicyEvaluation(ArchivePolicySettings Settings, DateTime At, IReadOnlyList<PolicyUnit> Candidates, IReadOnlyList<PolicyUnit> Excluded, int AlreadyArchived);

/// <summary>What a run of the policy did.</summary>
/// <param name="Ran">False when the policy is off (or the archive is not configured).</param>
/// <param name="Evaluation">The evaluation the run acted on.</param>
/// <param name="JobsQueued">Jobs enqueued.</param>
public sealed record PolicyRunResult(bool Ran, PolicyEvaluation Evaluation, int JobsQueued);

/// <summary>
/// The automatic archiving policy. Picks what to move to LTS: whole movies and whole seasons that were added a while ago,
/// that nobody played recently and that nobody is waiting to watch. It only reads the library database, the user data
/// and the inventory; it never touches the archive disk.
/// </summary>
public sealed partial class ArchivePolicy : IDisposable
{
    // Jellyfin keeps unmatched user data under this id
    private static readonly Guid PlaceholderId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _users;
    private readonly ITVSeriesManager _tvSeries;
    private readonly IDbContextFactory<JellyfinDbContext> _jellyfinDb;
    private readonly IServerConfigurationManager _config;
    private readonly ArchiveInventory _inventory;
    private readonly ArchiveJobStore _store;
    private readonly ArchiveRequestPlanner _planner;
    private readonly PlayedMarkService _marks;
    private readonly IArchiveDiskInfo _disk;
    private readonly ArchiveOptions _options;
    private readonly IEnumerable<IArchiveWatchlistSource> _watchlists;
    private readonly ILogger<ArchivePolicy> _logger;
    private readonly SemaphoreSlim _runGate = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchivePolicy"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="users">The user manager.</param>
    /// <param name="tvSeries">The TV series manager (Next Up).</param>
    /// <param name="jellyfinDb">The server database (user data in bulk).</param>
    /// <param name="config">The server configuration.</param>
    /// <param name="inventory">The inventory.</param>
    /// <param name="store">The job store.</param>
    /// <param name="planner">The planner.</param>
    /// <param name="marks">The manual played marks.</param>
    /// <param name="disk">The disk info.</param>
    /// <param name="options">The archive options (the LTS free-space margin).</param>
    /// <param name="watchlists">The optional watchlist sources (Discover requests).</param>
    /// <param name="logger">The logger.</param>
    public ArchivePolicy(
        ILibraryManager libraryManager,
        IUserManager users,
        ITVSeriesManager tvSeries,
        IDbContextFactory<JellyfinDbContext> jellyfinDb,
        IServerConfigurationManager config,
        ArchiveInventory inventory,
        ArchiveJobStore store,
        ArchiveRequestPlanner planner,
        PlayedMarkService marks,
        IArchiveDiskInfo disk,
        ArchiveOptions options,
        IEnumerable<IArchiveWatchlistSource> watchlists,
        ILogger<ArchivePolicy> logger)
    {
        _libraryManager = libraryManager;
        _users = users;
        _tvSeries = tvSeries;
        _jellyfinDb = jellyfinDb;
        _config = config;
        _inventory = inventory;
        _store = store;
        _planner = planner;
        _marks = marks;
        _disk = disk;
        _options = options;
        _watchlists = watchlists;
        _logger = logger;
    }

    /// <inheritdoc />
    public void Dispose() => _runGate.Dispose();

    /// <summary>Gets the policy as configured right now.</summary>
    /// <returns>The settings.</returns>
    public ArchivePolicySettings GetSettings()
        => ArchivePolicySettings.From(_config.GetConfiguration<JellyboostArchiveConfiguration>(JellyboostArchiveConfiguration.Key));

    /// <summary>Works out what the policy would archive now, without queueing anything. Works whether or not the policy is enabled.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The candidates and the excluded units.</returns>
    public Task<PolicyEvaluation> PreviewAsync(CancellationToken cancellationToken) => EvaluateAsync(GetSettings(), DateTime.UtcNow, cancellationToken);

    /// <summary>Archives what the policy selects, if the policy is enabled. Jobs have the policy origin, so playback cancels them.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What was done.</returns>
    public async Task<PolicyRunResult> RunAsync(CancellationToken cancellationToken)
    {
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = GetSettings();
            if (!settings.Enabled || !_inventory.IsEnabled)
            {
                return new PolicyRunResult(false, new PolicyEvaluation(settings, DateTime.UtcNow, [], [], 0), 0);
            }

            var evaluation = await EvaluateAsync(settings, DateTime.UtcNow, cancellationToken).ConfigureAwait(false);
            var queued = 0;
            foreach (var unit in evaluation.Candidates)
            {
                var outcomes = await _planner.EnqueueFilesAsync(unit.Files, ArchiveJob.KindArchive, ArchiveJob.OriginPolicy, null, null, null, cancellationToken).ConfigureAwait(false);
                queued += outcomes.Count(o => o.Outcome == "queued");
            }

            _logger.LogInformation("Archive policy: {Candidates} candidate(s), {Jobs} job(s) queued", evaluation.Candidates.Count, queued);
            return new PolicyRunResult(true, evaluation, queued);
        }
        finally
        {
            _runGate.Release();
        }
    }

    /// <summary>Evaluates the policy.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="now">The current time (UTC).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The evaluation.</returns>
    public async Task<PolicyEvaluation> EvaluateAsync(ArchivePolicySettings settings, DateTime now, CancellationToken cancellationToken)
    {
        // the archive only moves video (ArchiveRequestPlanner.IsSupported): music and the rest are never looked at
        var units = Group(_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            IsVirtualItem = false,
            Recursive = true,
            DtoOptions = new DtoOptions(false),
        }));

        var excluded = new List<PolicyUnit>();
        var alreadyArchived = 0;
        var activeJobs = await _store.ActiveAsync(cancellationToken).ConfigureAwait(false);
        var jobFiles = activeJobs.Select(j => j.FileId).ToHashSet();
        var watch = await LoadWatchAsync(now.AddDays(-settings.UnplayedDays), cancellationToken).ConfigureAwait(false);

        var eligible = new List<Work>();
        foreach (var unit in units)
        {
            // a linked alternate version is archived with its primary
            if (unit.Kind == "movie" && _planner.PrimaryOf((Video)unit.Items[0]).Id != unit.Id)
            {
                continue;
            }

            var tiers = unit.Items.Select(i => _planner.FileOf(i)).OfType<PlannedFile>()
                .Select(f => (File: f, Row: _inventory.GetByFile(f.FileId)))
                .ToList();
            if (tiers.Count == 0)
            {
                continue;
            }

            var onSts = tiers.Where(t => (t.Row?.Tier ?? StorageTier.Sts) == StorageTier.Sts).ToList();
            var moving = tiers.Any(t => t.Row is { Tier: StorageTier.Archiving or StorageTier.Restoring or StorageTier.StsDraining });
            if (onSts.Count == 0 && !moving)
            {
                alreadyArchived++;
                continue;
            }

            unit.AddedAt = unit.Items.Max(i => i.DateCreated);
            unit.LastPlayedAt = watch.LastPlayed(unit);
            unit.LastAccessAt = tiers.Select(t => AccessOf(t.Row)).Max();
            var reference = new[] { unit.LastPlayedAt, unit.LastAccessAt }.Max();

            // why not, in the order that tells an administrator most: movement, someone's interest, then time
            string? reason = null;
            string? detail = null;
            if (moving || tiers.Any(t => jobFiles.Contains(t.File.FileId)))
            {
                reason = moving ? "moving" : "job-active";
            }
            else if (watch.Protection(unit) is { } protection)
            {
                (reason, detail) = protection;
            }
            else if (unit.AddedAt > now.AddDays(-settings.MinAgeDays))
            {
                reason = "too-new";
                detail = ((int)(now - unit.AddedAt).TotalDays).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (reference is { } r && r > now.AddDays(-settings.UnplayedDays))
            {
                reason = unit.LastPlayedAt == reference ? "recently-played" : "recently-accessed";
                detail = ((int)(now - r).TotalDays).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (reason is not null)
            {
                excluded.Add(ToUnit(unit, [], 0, reason, detail));
                continue;
            }

            // a movie also moves its alternate versions; a season only the episodes still on STS
            var files = unit.Kind == "movie" ? _planner.Expand(unit.Items[0]).Where(f => (_inventory.GetByFile(f.FileId)?.Tier ?? StorageTier.Sts) == StorageTier.Sts).ToArray() : onSts.Select(t => t.File).ToArray();
            if (files.Length == 0)
            {
                continue;
            }

            var bytes = files.Sum(f => _inventory.GetByFile(f.FileId)?.Bytes is > 0 and var b ? b : _libraryManager.GetItemById(f.ItemId)?.Size ?? 0);
            eligible.Add(new Work(unit, files, bytes, reference is null ? "never-played" : "idle", reference is null ? null : ((int)(now - reference.Value).TotalDays).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        var selected = settings.UntilFree ? SelectUntilFree(eligible, settings, activeJobs, excluded) : eligible;
        selected = FitLtsBudget(selected, activeJobs, excluded);
        var candidates = selected.Select(w => ToUnit(w.Unit, w.Files, w.Bytes, w.Reason, w.Detail)).ToList();
        _logger.LogDebug("Archive policy evaluated: {Candidates} candidate(s), {Excluded} excluded, {Archived} already archived", candidates.Count, excluded.Count, alreadyArchived);
        return new PolicyEvaluation(settings, now, candidates, excluded, alreadyArchived);
    }

    private static PolicyUnit ToUnit(Unit unit, IReadOnlyList<PlannedFile> files, long bytes, string reason, string? detail)
        => new(unit.Kind, unit.Id, unit.SeriesId, unit.Title, files, bytes, unit.AddedAt, unit.LastPlayedAt, unit.LastAccessAt, reason, detail);

    // reading an archived file counts as playing it; so does a restore, which keeps a restored item from bouncing straight back
    private static DateTime? AccessOf(StorageTier? row)
        => row is null ? null : row.Tier == StorageTier.Sts ? new[] { row.LastAccess, row.MovedAt }.Max() : row.LastAccess;

    private static List<Unit> Group(IReadOnlyList<BaseItem> items)
    {
        var units = new List<Unit>();
        foreach (var movie in items.OfType<Movie>())
        {
            units.Add(new Unit("movie", movie.Id, null, movie.Name, [movie]));
        }

        foreach (var season in items.OfType<Episode>().Where(e => e.SeasonId != Guid.Empty).GroupBy(e => e.SeasonId))
        {
            var first = season.First();
            var items2 = season.Cast<BaseItem>().ToList();
            units.Add(new Unit("season", season.Key, first.SeriesId == Guid.Empty ? null : first.SeriesId, $"{first.SeriesName} S{first.ParentIndexNumber ?? 0:00}", items2));
        }

        return units;
    }

    private List<Work> SelectUntilFree(List<Work> eligible, ArchivePolicySettings settings, IReadOnlyList<ArchiveJob> activeJobs, List<PolicyUnit> excluded)
    {
        // what jobs already queued will free is counted, so a second run does not pile on
        var inflight = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var job in activeJobs.Where(j => j.Kind == ArchiveJob.KindArchive))
        {
            if (_libraryManager.GetItemById(job.ItemId)?.Path is { Length: > 0 } path)
            {
                var volume = _disk.GetVolumeId(path);
                inflight[volume] = inflight.GetValueOrDefault(volume) + Math.Max(0, job.BytesTotal - job.BytesDone);
            }
        }

        var selected = new List<Work>();
        foreach (var group in eligible.GroupBy(w => _disk.GetVolumeId(w.Path), StringComparer.Ordinal))
        {
            var path = group.First().Path;
            var total = _disk.GetTotalBytes(path);
            var free = _disk.GetFreeBytes(path);
            if (total <= 0 || free == long.MaxValue)
            {
                excluded.AddRange(group.Select(w => ToUnit(w.Unit, [], 0, "free-space-unknown", null)));
                continue;
            }

            var target = total / 100 * settings.TargetFreePercent;
            free += inflight.GetValueOrDefault(group.Key);
            foreach (var work in group.OrderBy(w => w.Unit.AddedAt).ThenBy(w => w.Unit.Title, StringComparer.Ordinal))
            {
                if (free >= target)
                {
                    excluded.Add(ToUnit(work.Unit, [], 0, "free-space-ok", null));
                    continue;
                }

                selected.Add(work);
                free += work.Bytes;
            }
        }

        // oldest first across volumes too, which is the order the jobs queue in
        return selected.OrderBy(w => w.Unit.AddedAt).ThenBy(w => w.Unit.Title, StringComparer.Ordinal).ToList();
    }

    /// <param name="staleBefore">Watching that stopped before this is abandoned: it no longer protects (in progress, Next Up).</param>
    private async Task<Watch> LoadWatchAsync(DateTime staleBefore, CancellationToken ct)
    {
        var users = _users.GetUsers().ToList();
        var userIds = users.Select(u => u.Id).ToHashSet();
        var active = users.Where(u => !u.HasPermission(PermissionKind.IsDisabled)).ToList();
        var activeIds = active.Select(u => u.Id).ToHashSet();

        // one query for everybody's plays, favorites and resume positions
        List<UserRow> rows;
        var db = await _jellyfinDb.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            rows = (await db.UserData.AsNoTracking()
                .Where(d => d.ItemId != PlaceholderId && (d.LastPlayedDate != null || d.IsFavorite || d.PlaybackPositionTicks > 0))
                .Select(d => new { d.ItemId, d.UserId, d.LastPlayedDate, d.IsFavorite, d.Played, d.PlaybackPositionTicks })
                .ToListAsync(ct).ConfigureAwait(false))
                .Where(d => userIds.Contains(d.UserId))
                .Select(d => new UserRow(d.ItemId, d.UserId, d.LastPlayedDate, d.IsFavorite, d.Played, d.PlaybackPositionTicks))
                .ToList();
        }

        // a manual "mark as played" stamps the date with now: count the play before it instead
        var marks = await _marks.LoadAsync(ct).ConfigureAwait(false);
        var watch = new Watch();
        foreach (var row in rows)
        {
            marks.TryGetValue((row.UserId, row.ItemId), out var mark);
            watch.AddPlay(row.ItemId, PlayedMarkService.Resolve(row.LastPlayedDate, mark));
            if (row.IsFavorite)
            {
                watch.AddFavorite(row.ItemId);
            }

            if (row.PlaybackPositionTicks > 0 && !row.Played && activeIds.Contains(row.UserId) && row.LastPlayedDate >= staleBefore)
            {
                watch.AddInProgress(row.ItemId);
            }
        }

        // Next Up: the episode each active user would watch next, in every series they watched lately
        foreach (var user in active)
        {
            ct.ThrowIfCancellationRequested();
            var nextUp = _tvSeries.GetNextUp(
                new NextUpQuery { User = user, EnableResumable = true, EnableTotalRecordCount = false, NextUpDateCutoff = staleBefore },
                new DtoOptions(false));
            foreach (var episode in nextUp.Items.OfType<Episode>())
            {
                watch.AddNextUp(episode.SeasonId);
            }
        }

        foreach (var source in _watchlists)
        {
            try
            {
                foreach (var entry in source.GetWatchlist())
                {
                    watch.AddListed(entry);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Watchlist source {Source} failed; the policy pass is abandoned rather than run without it", source.GetType().Name);
                throw;
            }
        }

        return watch;
    }

    private sealed record UserRow(Guid ItemId, Guid UserId, DateTime? LastPlayedDate, bool IsFavorite, bool Played, long PlaybackPositionTicks);

    private sealed record Work(Unit Unit, IReadOnlyList<PlannedFile> Files, long Bytes, string Reason, string? Detail)
    {
        public string Path => Unit.Items[0].Path ?? string.Empty;
    }

    private sealed class Unit
    {
        public Unit(string kind, Guid id, Guid? seriesId, string title, List<BaseItem> items)
        {
            Kind = kind;
            Id = id;
            SeriesId = seriesId;
            Title = title;
            Items = items;
        }

        public string Kind { get; }

        public Guid Id { get; }

        public Guid? SeriesId { get; }

        public string Title { get; }

        public List<BaseItem> Items { get; }

        public DateTime AddedAt { get; set; }

        public DateTime? LastPlayedAt { get; set; }

        public DateTime? LastAccessAt { get; set; }
    }

    /// <summary>Everything that says somebody is, or may be, interested in an item.</summary>
    private sealed class Watch
    {
        private readonly Dictionary<Guid, DateTime> _played = new();
        private readonly HashSet<Guid> _favorites = new();
        private readonly HashSet<Guid> _inProgress = new();
        private readonly HashSet<Guid> _nextUpSeasons = new();
        private readonly Dictionary<Guid, ArchiveWatchlistEntry> _listed = new();

        public void AddPlay(Guid itemId, DateTime? at)
        {
            if (at is { } t && (!_played.TryGetValue(itemId, out var old) || t > old))
            {
                _played[itemId] = DateTime.SpecifyKind(t, DateTimeKind.Utc);
            }
        }

        public void AddFavorite(Guid itemId) => _favorites.Add(itemId);

        public void AddInProgress(Guid itemId) => _inProgress.Add(itemId);

        public void AddNextUp(Guid seasonId) => _nextUpSeasons.Add(seasonId);

        public void AddListed(ArchiveWatchlistEntry entry) => _listed.TryAdd(entry.ItemId, entry);

        public DateTime? LastPlayed(Unit unit)
        {
            DateTime? latest = null;
            foreach (var item in unit.Items)
            {
                if (_played.TryGetValue(item.Id, out var t) && (latest is null || t > latest))
                {
                    latest = t;
                }
            }

            return latest;
        }

        public (string Reason, string? Detail)? Protection(Unit unit)
        {
            if (unit.Kind == "movie")
            {
                var id = unit.Items[0].Id;
                if (_favorites.Contains(id))
                {
                    return ("favorite", null);
                }

                if (_inProgress.Contains(id))
                {
                    return ("in-progress", null);
                }

                return _listed.TryGetValue(id, out var m) ? (m.Reason, m.Detail) : null;
            }

            // a season: its own favorite, its series' favorite, a favorite episode; nobody mid-episode or next in line in it
            if (unit.SeriesId is { } series && _favorites.Contains(series))
            {
                return ("favorite-series", null);
            }

            if (_favorites.Contains(unit.Id))
            {
                return ("favorite-season", null);
            }

            if (unit.Items.Any(i => _favorites.Contains(i.Id)))
            {
                return ("favorite", null);
            }

            if (unit.Items.Any(i => _inProgress.Contains(i.Id)))
            {
                return ("in-progress", null);
            }

            if (_nextUpSeasons.Contains(unit.Id))
            {
                return ("next-up", null);
            }

            if (_listed.TryGetValue(unit.Id, out var s) || (unit.SeriesId is { } sid && _listed.TryGetValue(sid, out s)))
            {
                return (s.Reason, s.Detail);
            }

            return null;
        }
    }
}
