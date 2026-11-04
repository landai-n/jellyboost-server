using System.Globalization;
using System.Text.Json;
using Jellyboost.Archive.Api;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Jellyboost.Abstractions;
using Jellyfin.Data.Enums;
using MediaBrowser.Providers.MediaInfo;
using Microsoft.Extensions.DependencyInjection;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive.Migration;

/// <summary>
/// One-time migration from Archiverr (the external archiving system) to the built-in archive. For each title in Archiverr's
/// <c>archive_index</c> it finds or recreates the library item (movie, series, season, episode) at its STS path, records the
/// file and its sidecars in the inventory as LTS (the item's path is the LTS file, as after a swap by the mover), copies the
/// watched state from Archiverr's stub items, and finally removes the stub libraries. A dry run reads only
/// <c>archiverr.db</c>, STS and the Jellyfin database; it never touches LTS and writes nothing.
/// </summary>
public sealed partial class ArchiverrMigrationService
{
    /// <summary>Key of the row in <c>ImportMarkers</c>.</summary>
    public const string MarkerKey = "archiverr-migration";

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly object _stateLock = new();
    private bool _running;
    private bool _runDry;
    private DateTime? _runStartedAt;
    private string? _phase;
    private int? _done;
    private int? _total;
    private ArchiverrMigrationReport? _lastReport;
    private string? _lastError;

    private readonly ArchiveInventory _inventory;
    private readonly ArchiveOptions _archiveOptions;
    private readonly JellyboostDatabase _database;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IUserDataManager _userData;
    private readonly IFileSystem _fileSystem;
    private readonly ArchivePreparationService _preparation;
    private readonly ILogger<ArchiverrMigrationService> _logger;
    private readonly IServiceProvider _services;

    /// <summary>Initializes a new instance of the <see cref="ArchiverrMigrationService"/> class.</summary>
    /// <param name="inventory">The inventory.</param>
    /// <param name="archiveOptions">The archive options.</param>
    /// <param name="database">The Jellyboost database.</param>
    /// <param name="library">The library manager.</param>
    /// <param name="users">The user manager.</param>
    /// <param name="userData">The user data manager.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="preparation">The preparation service.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="services">The service provider (the probe provider is created from it).</param>
    public ArchiverrMigrationService(
        ArchiveInventory inventory,
        ArchiveOptions archiveOptions,
        JellyboostDatabase database,
        ILibraryManager library,
        IUserManager users,
        IUserDataManager userData,
        IFileSystem fileSystem,
        ArchivePreparationService preparation,
        ILogger<ArchiverrMigrationService> logger,
        IServiceProvider services)
    {
        _services = services;
        _inventory = inventory;
        _archiveOptions = archiveOptions;
        _database = database;
        _library = library;
        _users = users;
        _userData = userData;
        _fileSystem = fileSystem;
        _preparation = preparation;
        _logger = logger;
    }

    /// <summary>Gets the options from the archive configuration (what the startup step and the endpoint use).</summary>
    /// <returns>The options.</returns>
    public ArchiverrMigrationOptions ConfiguredOptions() => new()
    {
        DatabasePath = _archiveOptions.ArchiverrDatabasePath ?? string.Empty,
        StubRoots = [.. _archiveOptions.ArchiverrStubRoots],
    };

    /// <summary>Gets a value indicating whether a real run was recorded in <c>ImportMarkers</c>.</summary>
    /// <returns>True when the marker row exists.</returns>
    public bool HasMarker()
    {
        using var db = _database.CreateContext();
        return db.ImportMarkers.AsNoTracking().Any(m => m.Key == MarkerKey);
    }

    /// <summary>
    /// The startup step: runs the migration for real when the archive and the database path are configured and no marker exists.
    /// </summary>
    /// <param name="options">The options; null for the configured ones.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The report, or null when there was nothing to do.</returns>
    public async Task<ArchiverrMigrationReport?> RunIfNeededAsync(ArchiverrMigrationOptions? options, CancellationToken ct)
    {
        options ??= ConfiguredOptions();
        if (!_inventory.IsEnabled || string.IsNullOrWhiteSpace(options.DatabasePath))
        {
            return null;
        }

        await _database.EnsureMigratedAsync(ct).ConfigureAwait(false);
        if (HasMarker())
        {
            return null;
        }

        if (!File.Exists(options.DatabasePath))
        {
            _logger.LogWarning("Archiverr migration: {Path} does not exist; nothing to migrate", options.DatabasePath);
            return null;
        }

        return await RunAsync(options, false, ct).ConfigureAwait(false);
    }

    /// <summary>Runs the migration. Safe to run again: titles already in the inventory are left alone.</summary>
    /// <param name="options">The options; null for the configured ones.</param>
    /// <param name="dryRun">True to report without touching LTS or writing anything.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The report.</returns>
    public Task<ArchiverrMigrationReport> RunAsync(ArchiverrMigrationOptions? options, bool dryRun, CancellationToken ct)
        => RunCoreAsync(options, dryRun, false, ct);

    /// <summary>
    /// Starts the migration in the background and returns at once; follow it with <see cref="GetStatus"/>. Nothing is queued: when a
    /// run is already in progress, nothing starts. The run is not tied to any request.
    /// </summary>
    /// <param name="options">The options; null for the configured ones.</param>
    /// <param name="dryRun">True to report without touching LTS or writing anything.</param>
    /// <returns>True when the run started, false when another one is in progress.</returns>
    public bool TryStartInBackground(ArchiverrMigrationOptions? options, bool dryRun)
    {
        if (!Gate.Wait(0))
        {
            return false;
        }

        BeginState(dryRun);
        _ = Task.Run(async () =>
        {
            try
            {
                await RunCoreAsync(options, dryRun, true, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // nobody awaits a background run: the failure is logged and kept for the status
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.LogError(ex, "Archiverr migration failed");
                lock (_stateLock)
                {
                    _lastError = ex.Message;
                }
            }
            finally
            {
                EndState();
                Gate.Release();
            }
        });
        return true;
    }

    /// <summary>Gets the state of the current run (progress) and the report of the last finished one.</summary>
    /// <returns>The status.</returns>
    public JellyboostArchiverrMigrationStatus GetStatus()
    {
        lock (_stateLock)
        {
            return new JellyboostArchiverrMigrationStatus
            {
                Running = _running,
                DryRun = _runDry,
                StartedAt = _runStartedAt,
                Phase = _phase,
                Done = _done,
                Total = _total,
                LastReport = _lastReport,
                LastError = _lastError,
            };
        }
    }

    private void BeginState(bool dryRun)
    {
        lock (_stateLock)
        {
            _running = true;
            _runDry = dryRun;
            _runStartedAt = DateTime.UtcNow;
            _phase = null;
            _done = null;
            _total = null;
            _lastError = null;
        }
    }

    private void EndState()
    {
        lock (_stateLock)
        {
            _running = false;
            _phase = null;
            _done = null;
            _total = null;
        }
    }

    private void SetProgress(string phase, int? done = null, int? total = null)
    {
        lock (_stateLock)
        {
            _phase = phase;
            _done = done;
            _total = total;
        }
    }

    private async Task<ArchiverrMigrationReport> RunCoreAsync(ArchiverrMigrationOptions? options, bool dryRun, bool gateHeld, CancellationToken ct)
    {
        options ??= ConfiguredOptions();
        var report = new ArchiverrMigrationReport { DryRun = dryRun, StartedAt = DateTime.UtcNow };
        if (!_inventory.IsEnabled)
        {
            report.NotRunReason = "archiving is not configured (no LTS root)";
            return Finish(report);
        }

        if (string.IsNullOrWhiteSpace(options.DatabasePath))
        {
            report.NotRunReason = "no Archiverr database configured (ArchiverrDatabasePath)";
            return Finish(report);
        }

        if (!File.Exists(options.DatabasePath))
        {
            report.NotRunReason = "the Archiverr database " + options.DatabasePath + " does not exist";
            return Finish(report);
        }

        if (!gateHeld)
        {
            await Gate.WaitAsync(ct).ConfigureAwait(false);
            BeginState(dryRun);
        }

        try
        {
            await _database.EnsureMigratedAsync(ct).ConfigureAwait(false);
            report.Ran = true;
            var run = new Run(this, options, dryRun, report);
            await run.ExecuteAsync(ct).ConfigureAwait(false);
            if (!dryRun)
            {
                WriteMarker(report);
            }

            // the report is published before the run counts as finished, so a poller never sees Running=false with the old report
            return Finish(report);
        }
        finally
        {
            if (!gateHeld)
            {
                EndState();
                Gate.Release();
            }
        }
    }

    private static string Describe(ArchiverrMigrationReport r)
        => $"{(r.DryRun ? "dry run: " : string.Empty)}{r.Migrated} migrated, {r.AlreadyMigrated} already migrated, {r.Skipped} skipped, {r.Failed} failed; {r.Files} file(s), {r.Bytes} bytes; {r.FollowUps.Count} follow-up(s)";

    private ArchiverrMigrationReport Finish(ArchiverrMigrationReport report)
    {
        report.FinishedAt = DateTime.UtcNow;
        lock (_stateLock)
        {
            _lastReport = report;
        }

        if (!report.Ran)
        {
            _logger.LogInformation("Archiverr migration did not run: {Reason}", report.NotRunReason);
            return report;
        }

        foreach (var t in report.Titles)
        {
            _logger.Log(
                t.Status == TitleStatus.Failed ? LogLevel.Warning : LogLevel.Information,
                "Archiverr migration: {Key}: {Status}{Reason}{Warnings}",
                t.Key,
                t.Status,
                t.Reason is null ? string.Empty : " (" + t.Reason + ")",
                t.Warnings.Count == 0 ? string.Empty : " [" + string.Join("; ", t.Warnings) + "]");
        }

        foreach (var s in report.StubLibraries)
        {
            _logger.LogInformation("Archiverr migration: stub library {Root}: removed={Removed}{Reason}", s.Root, s.Removed, s.Reason is null ? string.Empty : " (" + s.Reason + ")");
        }

        foreach (var f in report.FollowUps)
        {
            _logger.LogWarning("Archiverr migration follow-up: {FollowUp}", f);
        }

        _logger.LogInformation("Archiverr migration finished, {Summary}", Describe(report));
        return report;
    }

    private void WriteMarker(ArchiverrMigrationReport report)
    {
        using var db = _database.CreateContext();
        var marker = db.ImportMarkers.FirstOrDefault(m => m.Key == MarkerKey);
        var details = Describe(report);
        if (marker is null)
        {
            db.ImportMarkers.Add(new ImportMarker { Key = MarkerKey, At = DateTime.UtcNow, Details = details });
        }
        else
        {
            marker.At = DateTime.UtcNow;
            marker.Details = details;
        }

        db.SaveChanges();
    }

    // ------------------------------------------------------------------ one run

    private sealed class Title
    {
        public string Category { get; init; } = string.Empty;

        public string Name { get; init; } = string.Empty;

        public ArchiverrKind Kind { get; init; }

        /// <summary>Gets the index rows of the title: one for a movie or a whole series, one per season for a partly archived series.</summary>
        public List<ArchiverrIndexRow> Rows { get; } = [];

        public string Key => Category + "/" + Name;

        public bool WholeSeries => Rows.Any(r => r.Parent is null);

        public ArchiverrMeta Meta { get; set; } = new();

        public ArchiverrStub? Stub { get; set; }

        public string? LiveRoot { get; set; }

        /// <summary>Gets or sets the library folder of the live root: the parent the scanner gives to movies and series.</summary>
        public Folder? Collection { get; set; }

        public Dictionary<string, TitleResult> Results { get; } = new(StringComparer.Ordinal);

        /// <summary>Gets or sets a value indicating whether the stub may go although not every row is done (the title is on STS already).</summary>
        public bool StubReleased { get; set; }

        public bool IsLoose => Kind == ArchiverrKind.Movie && ArchiverrNaming.IsVideoFile(Name);

        public string StubName => ArchiverrNaming.StubName(Name);
    }

    private sealed class World
    {
        public Dictionary<string, string> LiveRoots { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, Folder> Collections { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> Conflicts { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> StubRoots { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed partial class Run
    {
        private readonly ArchiverrMigrationService _s;
        private readonly ArchiverrMigrationOptions _o;
        private readonly bool _dry;
        private readonly ArchiverrMigrationReport _r;
        private readonly World _w = new();
        private ArchiverrData _data = new();
        private readonly List<(Video Item, TitleResult Result)> _probe = [];

        public Run(ArchiverrMigrationService s, ArchiverrMigrationOptions o, bool dry, ArchiverrMigrationReport r)
        {
            _s = s;
            _o = o;
            _dry = dry;
            _r = r;
        }

        private ILogger Log => _s._logger;

        public async Task ExecuteAsync(CancellationToken ct)
        {
            _s.SetProgress("reading");
            _data = ArchiverrDatabase.Read(_o.DatabasePath);
            Log.LogInformation(
                "Archiverr migration ({Mode}): {Index} archive index row(s), {Archived} archived item(s), {Meta} metadata row(s) in {Path}",
                _dry ? "dry run" : "real run",
                _data.Index.Count,
                _data.ArchivedItems.Count,
                _data.Meta.Count,
                _o.DatabasePath);

            await BuildWorldAsync(ct).ConfigureAwait(false);
            var titles = BuildTitles();
            foreach (var t in titles)
            {
                Preflight(t);
            }

            await RepairEpisodeNamesAsync(titles, ct).ConfigureAwait(false);
            if (_dry)
            {
                DryRunReport(titles);
                return;
            }

            // titles already recorded, failed or skipped before any disk work need no look at the disk
            var toList = titles
                .Where(t => t.Results.Count > 0 && t.Results.Values.All(x => x.Status is not (TitleStatus.Failed or TitleStatus.Skipped)) && t.Results.Values.Any(x => x.Status != TitleStatus.AlreadyMigrated))
                .ToList();

            _s.SetProgress("listing");
            var lister = new ArchiverrLtsLister(_s._inventory.LtsPrefix.TrimEnd(Path.DirectorySeparatorChar), _data, Log);
            var listing = toList.Count == 0
                ? new Dictionary<string, LtsTitleListing>()
                : lister.List(toList.Select(t => (t.Category, t.Name)), _r.Lts);

            var seriesGroups = new List<SeriesWork>();
            var titleNo = 0;
            foreach (var t in toList)
            {
                ct.ThrowIfCancellationRequested();
                _s.SetProgress("migrating", titleNo++, toList.Count);
                try
                {
                    var l = listing[t.Key];
                    if (l.Missing is not null)
                    {
                        Fail(t, "missing on LTS: " + l.Missing);
                    }
                    else if (t.Kind == ArchiverrKind.Movie)
                    {
                        await MigrateMovieAsync(t, l, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        seriesGroups.Add(PlanSeries(t, l));
                    }
                }
#pragma warning disable CA1031 // one title must never stop the others
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    Log.LogError(ex, "Archiverr migration: {Key} failed", t.Key);
                    Fail(t, ex.GetType().Name + ": " + ex.Message);
                }
            }

            _s.SetProgress("migrating", toList.Count, toList.Count);
            await MigrateSeriesAsync(seriesGroups, ct).ConfigureAwait(false);
            await ProbeAllAsync(ct).ConfigureAwait(false);
            _s.SetProgress("cleaning");
            await RemoveStubsAsync(titles, ct).ConfigureAwait(false);
            CollectFollowUps(titles);
        }

        // ------------------------------------------------------------ world and titles

        private Folder? FindLibraryFolder(string root)
            => _s._library.RootFolder.Children.OfType<Folder>().FirstOrDefault(f => string.Equals(f.Path?.TrimEnd('/', Path.DirectorySeparatorChar), root, StringComparison.Ordinal))
                ?? _s._library.FindByPath(root, true) as Folder;

        private async Task BuildWorldAsync(CancellationToken ct)
        {
            var folders = _s._library.GetVirtualFolders();
            var stubRoots = _o.StubRoots.Select(p => p.TrimEnd('/', Path.DirectorySeparatorChar)).Where(p => p.Length > 0).ToList();
            if (stubRoots.Count == 0)
            {
                stubRoots = folders.SelectMany(f => f.Locations ?? [])
                    .Where(l => string.Equals(Path.GetFileName(Path.GetDirectoryName(l.TrimEnd('/', Path.DirectorySeparatorChar))), "archived", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }

            foreach (var root in stubRoots)
            {
                _w.StubRoots[Path.GetFileName(root)] = root;
            }

            var live = folders.SelectMany(f => f.Locations ?? [])
                .Select(l => l.TrimEnd('/', Path.DirectorySeparatorChar))
                .Where(l => !stubRoots.Contains(l, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (!_dry && live.Any(l => FindLibraryFolder(l) is null))
            {
                // an empty library has no folder item until the top folders are validated (a library whose titles are all archived)
                await _s._library.ValidateTopLibraryFolders(ct).ConfigureAwait(false);
            }

            foreach (var loc in live)
            {
                var cat = Path.GetFileName(loc);
                try
                {
                    ArchiveLayout.EnsureUniqueLeaf(loc, live);
                }
                catch (InvalidOperationException ex)
                {
                    _w.Conflicts[cat] = ex.Message;
                    continue;
                }

                if (!_w.LiveRoots.ContainsKey(cat) && FindLibraryFolder(loc) is { } folder)
                {
                    _w.LiveRoots[cat] = loc;
                    _w.Collections[cat] = folder;
                }
            }
        }

        private List<Title> BuildTitles()
        {
            var map = new Dictionary<string, Title>(StringComparer.Ordinal);
            var order = new List<Title>();
            foreach (var row in _data.Index)
            {
                var segs = row.Item.Split('/');
                var key = segs.Length >= 2 ? segs[0] + "/" + segs[1] : row.Item;
                if (!map.TryGetValue(key, out var title))
                {
                    if (segs.Length < 2 || segs.Any(string.IsNullOrEmpty))
                    {
                        var bad = new Title { Category = row.Item, Name = string.Empty, Kind = ArchiverrKind.Movie };
                        bad.Rows.Add(row);
                        bad.Results[row.Item] = NewResult(row.Item, "unknown", TitleStatus.Skipped, "malformed key in archive_index");
                        order.Add(bad);
                        continue;
                    }

                    title = new Title { Category = segs[0], Name = segs[1], Kind = ArchiverrNaming.KindOf(segs[0]) };
                    map[key] = title;
                    order.Add(title);
                }

                title.Rows.Add(row);
            }

            foreach (var t in order.Where(t => t.Name.Length > 0))
            {
                _data.Meta.TryGetValue(t.Key, out var meta);
                t.Meta = meta ?? new ArchiverrMeta();
            }

            return order;
        }

        private static TitleResult NewResult(string key, string kind, string status, string? reason)
            => new() { Key = key, Kind = kind, Status = status, Reason = reason };

        private void Fail(Title t, string reason)
        {
            foreach (var res in t.Results.Values.Where(x => x.Status != TitleStatus.AlreadyMigrated))
            {
                res.Status = TitleStatus.Failed;
                res.Reason = reason;
            }
        }

        private void Skip(Title t, string reason)
        {
            foreach (var res in t.Results.Values)
            {
                res.Status = TitleStatus.Skipped;
                res.Reason = reason;
            }
        }

        /// <summary>Everything that needs only STS, the Jellyfin database and archiverr.db: roots, stub, matches, rows already recorded.</summary>
        private void Preflight(Title t)
        {
            if (t.Name.Length == 0)
            {
                _r.Titles.Add(t.Results.Values.First());
                return;
            }

            var kind = t.Kind.ToString().ToLowerInvariant();
            foreach (var row in t.Rows)
            {
                t.Results[row.Item] = NewResult(row.Item, kind, TitleStatus.WouldMigrate, null);
            }

            // a series whole row and season rows cannot both exist; the whole row wins and the season rows ride along
            _r.Titles.AddRange(t.Results.Values);

            if (t.Kind == ArchiverrKind.Music)
            {
                Skip(t, "music is not migrated (the built-in archive handles movies and series); the album folders stay on LTS");
                return;
            }

            if (_w.Conflicts.TryGetValue(t.Category, out var conflict))
            {
                Fail(t, conflict);
                return;
            }

            if (!_w.LiveRoots.TryGetValue(t.Category, out var root))
            {
                Fail(t, $"no scanned library folder named '{t.Category}' to recreate the title in (an empty or never scanned library has none; scan it and run again). Live libraries seen: {string.Join(", ", _w.LiveRoots.Keys)}");
                return;
            }

            t.LiveRoot = root;
            t.Collection = _w.Collections[t.Category];
            if (_w.StubRoots.TryGetValue(t.Category, out var stubRoot))
            {
                t.Stub = ArchiverrStub.Read(Path.Combine(stubRoot, t.StubName), t.Kind == ArchiverrKind.Series);
            }

            foreach (var res in t.Results.Values)
            {
                var recorded = RecordedRows(t, res.Key).Count;
                if (recorded > 0)
                {
                    res.Status = TitleStatus.AlreadyMigrated;
                    res.Reason = "already in the inventory";
                    res.Files = recorded;
                }
            }

            if (t.Stub is null && _w.StubRoots.TryGetValue(t.Category, out var missingStubRoot))
            {
                foreach (var res in t.Results.Values.Where(x => x.Status == TitleStatus.WouldMigrate))
                {
                    res.Warnings.Add("no stub folder " + Path.Combine(missingStubRoot, t.StubName) + ": metadata from archiverr.db only, no artwork");
                }
            }

            if (!_dry)
            {
                return;
            }

            if (t.Kind == ArchiverrKind.Movie)
            {
                var stsFile = t.IsLoose ? Path.Combine(root, t.Name) : null;
                var existing = FindLiveMovie(t, stsFile, out var ambiguous);
                foreach (var res in t.Results.Values.Where(x => x.Status == TitleStatus.WouldMigrate))
                {
                    res.Match = existing is not null ? "existing item " + existing.Path : ambiguous ? "ambiguous" : "will be created";
                    res.Warnings.Add("the LTS directory is read in the real run to find the media file");
                    if (ambiguous)
                    {
                        res.Status = TitleStatus.Failed;
                        res.Reason = "several live movies share the provider ids of the stub";
                    }
                }
            }
            else
            {
                var show = Path.Combine(root, t.Name);
                var series = _s._library.FindByPath(show, true) as Series ?? FindLiveSeries(t);
                foreach (var res in t.Results.Values.Where(x => x.Status == TitleStatus.WouldMigrate))
                {
                    res.Match = series is not null ? "existing series " + series.Path : "series folder will be created";
                    res.Warnings.Add("seasons and episode files are read from the LTS directory in the real run");
                }
            }
        }

        private void DryRunReport(List<Title> titles)
        {
            var needsListing = titles.Where(t => t.Results.Values.Any(r => r.Status == TitleStatus.WouldMigrate)).ToList();
            _r.Lts.Performed = false;
            _r.Lts.TitlesToList = needsListing.Select(t => t.Key).Distinct().Count();
            foreach (var kv in _w.StubRoots)
            {
                var res = StubResult(kv.Key, kv.Value);
                var blocking = titles.Count(t => t.Category.Equals(kv.Key, StringComparison.OrdinalIgnoreCase) && !StubGoes(t) && t.Results.Values.Any(x => !x.IsDone));
                RemoveTitleStubs(titles.Where(t => t.Category.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)).ToList(), kv.Value, res);
                res.Reason = (blocking == 0 ? "would be removed after the migration" : $"would be kept: {blocking} title(s) cannot be migrated")
                    + (res.TitleStubsRemoved == 0 ? string.Empty : $"; the stubs of {res.TitleStubsRemoved} title(s) would be removed one by one");
                _r.StubLibraries.Add(res);
            }

            CollectFollowUps(titles);
            _r.FollowUps.Add($"The real run reads the archive disk once ({_r.Lts.TitlesToList} title directories; names and sizes only, no file is opened).");
        }

        private StubLibraryResult StubResult(string category, string root)
        {
            var res = new StubLibraryResult { Root = root, Category = category };
            var vf = _s._library.GetVirtualFolders().FirstOrDefault(f => (f.Locations ?? []).Any(l => string.Equals(l.TrimEnd('/', Path.DirectorySeparatorChar), root, StringComparison.Ordinal)));
            res.Library = vf?.Name;
            res.StubFolders = Directory.Exists(root) ? Directory.EnumerateDirectories(root).Count() : 0;
            res.StubItems = StubItems(root).Count;
            return res;
        }

        private List<BaseItem> StubItems(string root)
        {
            var prefix = root.TrimEnd('/', Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return _s._library.GetItemList(new InternalItemsQuery
            {
                Recursive = true,
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode],
                DtoOptions = new DtoOptions(false),
            }).Where(i => i.Path is { } p && p.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        }

        // ------------------------------------------------------------ inventory lookups (memory only)

        private List<StorageTier> RecordedRows(Title t, string indexKey)
        {
            var prefixes = new List<string> { Path.Combine(_s._inventory.LtsPrefix, indexKey) };
            if (indexKey.Split('/').Length == 3)
            {
                var s = indexKey.Split('/');
                prefixes.Add(Path.Combine(_s._inventory.LtsPrefix, s[0], s[1], s[1], s[2]));
            }
            else
            {
                prefixes.Add(Path.Combine(_s._inventory.LtsPrefix, t.Category, t.Category, t.Name));
                prefixes.Add(Path.Combine(_s._inventory.LtsPrefix, t.Category, t.Name, t.Name));
            }

            return _s._inventory.All().Where(row => prefixes.Any(p => row.LtsPath.Equals(p, StringComparison.Ordinal) || row.LtsPath.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.Ordinal))).ToList();
        }

        // ------------------------------------------------------------ matching live items

        private Dictionary<string, string> ProviderIds(Title t, BaseItem? stubItem)
        {
            var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Add(IEnumerable<KeyValuePair<string, string>> source)
            {
                foreach (var (k, v) in source)
                {
                    var key = ArchiverrStub.NormalizeProvider(k);
                    if (!string.IsNullOrWhiteSpace(v) && !ids.ContainsKey(key))
                    {
                        ids[key] = v;
                    }
                }
            }

            if (stubItem is not null)
            {
                Add(stubItem.ProviderIds);
            }

            if (t.Stub is not null)
            {
                Add(t.Stub.Nfo.ProviderIds);
            }

            Add(t.Meta.ProviderIds);
            return ids;
        }

        private BaseItem? FindStubItem(Title t)
        {
            if (!_w.StubRoots.TryGetValue(t.Category, out var stubRoot))
            {
                return null;
            }

            var dir = Path.Combine(stubRoot, t.StubName);
            if (t.Kind == ArchiverrKind.Series)
            {
                return _s._library.FindByPath(dir, true) as Series;
            }

            var strm = t.Stub?.StrmFile ?? Path.Combine(dir, t.StubName + ".strm");
            return _s._library.FindByPath(strm, false) as Movie;
        }

        private bool UnderStubRoot(string? path)
            => path is not null && _w.StubRoots.Values.Any(r => path.StartsWith(r.TrimEnd('/', Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal));

        private Movie? FindLiveMovie(Title t, string? looseSts, out bool ambiguous)
        {
            ambiguous = false;
            var root = t.LiveRoot!;
            var stubItem = FindStubItem(t);
            var ids = ProviderIds(t, stubItem);

            // (a) the original is still in the library: same folder or file name
            var dir = Path.Combine(root, t.StubName) + Path.DirectorySeparatorChar;
            var byPath = _s._library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie], Recursive = true, DtoOptions = new DtoOptions(false) })
                .OfType<Movie>()
                .Where(m => m.Path is { } p && !UnderStubRoot(p) && !_s._inventory.IsArchivedPath(p) && (looseSts is not null ? p.Equals(looseSts, StringComparison.Ordinal) : p.StartsWith(dir, StringComparison.Ordinal)))
                .ToList();
            if (byPath.Count == 1)
            {
                return byPath[0];
            }

            // (b) the same movie under another name, by provider id
            if (ids.Count > 0)
            {
                var wanted = ids.Where(kv => kv.Key is "Tmdb" or "Imdb").ToDictionary(kv => kv.Key, kv => kv.Value);
                if (wanted.Count > 0)
                {
                    var matches = _s._library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie], Recursive = true, HasAnyProviderId = wanted, DtoOptions = new DtoOptions(false) })
                        .OfType<Movie>()
                        .Where(m => m.Path is { } p && !UnderStubRoot(p) && !_s._inventory.IsArchivedPath(p) && p.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        .ToList();
                    if (matches.Count == 1)
                    {
                        return matches[0];
                    }

                    ambiguous = matches.Count > 1;
                }
            }

            return null;
        }

        private Series? FindLiveSeries(Title t)
        {
            var ids = ProviderIds(t, FindStubItem(t)).Where(kv => kv.Key is "Tvdb" or "Tmdb" or "Imdb").ToDictionary(kv => kv.Key, kv => kv.Value);
            if (ids.Count == 0)
            {
                return null;
            }

            var matches = _s._library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Series], Recursive = true, HasAnyProviderId = ids, DtoOptions = new DtoOptions(false) })
                .OfType<Series>()
                .Where(m => m.Path is { } p && !UnderStubRoot(p) && p.StartsWith(t.LiveRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        // ------------------------------------------------------------ movies

        private static bool IsMedia(string name) => ArchiverrNaming.IsVideoFile(name);

        private async Task MigrateMovieAsync(Title t, LtsTitleListing l, CancellationToken ct)
        {
            var res = t.Results[t.Key];
            var root = t.LiveRoot!;
            var media = l.Files.Where(f => IsMedia(Path.GetFileName(f.Path))).ToList();
            if (media.Count == 0)
            {
                Fail(t, "no media file found on LTS in " + (l.Dir ?? t.Key));
                return;
            }

            var main = t.IsLoose ? media[0] : media.OrderByDescending(f => f.Bytes).First();
            foreach (var extra in media.Where(f => !ReferenceEquals(f, main)))
            {
                res.Warnings.Add("extra media file left on LTS, not migrated: " + extra.Rel);
            }

            var stsDir = t.IsLoose ? root : Path.Combine(root, t.Name);
            var stsFile = Path.Combine(stsDir, main.Rel.Replace('/', Path.DirectorySeparatorChar));
            var existing = FindLiveMovie(t, t.IsLoose ? stsFile : null, out var ambiguous);
            if (ambiguous)
            {
                Fail(t, "several live movies share the provider ids of the stub");
                return;
            }

            Movie? movie = null;
            if (existing is not null)
            {
                if (_s._inventory.GetByItem(existing.Id) is not null)
                {
                    res.Status = TitleStatus.AlreadyMigrated;
                    res.Reason = "the existing item is already archived";
                    return;
                }

                if (File.Exists(existing.Path) && !_s._inventory.IsArchivedPath(existing.Path))
                {
                    Skip(t, "the movie is on STS as well (" + existing.Path + "); two copies, left alone for an administrator to decide");
                    t.StubReleased = true; // the movie is in the library: the stub is a double; what it knew of watched state goes to the live item first
                    if (FindStubItem(t) is { } stubOfLive && CopyUserData(stubOfLive, existing, ct) is > 0 and var n)
                    {
                        res.Warnings.Add($"user data of {n} user(s) copied from the stub");
                    }

                    return;
                }

                movie = existing;
                stsFile = existing.Path;
                stsDir = Path.GetDirectoryName(stsFile)!;
                res.Match = "existing item";
            }
            else if (File.Exists(stsFile))
            {
                Skip(t, "a file is on STS at " + stsFile + " but not in the library; two copies, left alone");
                t.StubReleased = true;
                return;
            }

            var id = movie?.Id ?? _s._library.GetNewItemId(stsFile, typeof(Movie));
            if (movie is null && _s._library.GetItemById(id) is Movie byId)
            {
                movie = byId;
                res.Match = "existing item";
            }

            if (_s._inventory.GetByItem(id) is not null)
            {
                res.Status = TitleStatus.AlreadyMigrated;
                res.Reason = "already in the inventory";
                return;
            }

            if (!t.IsLoose)
            {
                EnsureMarker(stsDir, always: true);
            }

            var stubItem = FindStubItem(t);
            var sidecars = l.Files.Where(f => !ReferenceEquals(f, main) && !IsMedia(Path.GetFileName(f.Path)) && IsSidecarOf(main, f)).ToList();
            var unmanaged = l.Files.Count - sidecars.Count - media.Count;
            if (unmanaged > 0)
            {
                res.Warnings.Add($"{unmanaged} other file(s) stay on LTS and are not tracked (artwork, extras)");
            }

            var pairs = sidecars.Select(f => new ArchiveInventory.SidecarPair(Path.Combine(Path.GetDirectoryName(stsFile)!, Path.GetFileName(f.Path)), f.Path)).ToList();
            var created = movie is null;
            if (movie is null)
            {
                movie = NewMovie(t, id, stsFile, main, stubItem);
                await ApplyArtworkAsync(movie, t.Stub, ct).ConfigureAwait(false);
                _s._library.CreateItem(movie, t.Collection);
                res.Match = "created";
            }
            else
            {
                movie.Path = main.Path;
                await _s._library.UpdateItemAsync(movie, movie.GetParent(), ItemUpdateType.None, ct).ConfigureAwait(false);
                _s._preparation.RewriteExternalSubtitlePaths(movie.Id, pairs.ToDictionary(p => p.Sts, p => p.Lts), ct);
                if (stubItem is not null && movie.ProviderIds.Count == 0)
                {
                    FillProviderIds(movie, ProviderIds(t, stubItem));
                    await movie.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                }
            }

            if (created)
            {
                await ReattachAsync(movie, res, ct).ConfigureAwait(false); // an item that existed has its own user data
            }

            var copied = stubItem is null ? 0 : CopyUserData(stubItem, movie, ct);

            var row = new StorageTier
            {
                FileId = movie.Id,
                ItemIds = JsonSerializer.Serialize(new[] { movie.Id }),
                Tier = StorageTier.Lts,
                StsPath = stsFile,
                LtsPath = main.Path,
                Sidecars = JsonSerializer.Serialize(pairs),
                Bytes = main.Bytes,
                MovedAt = ParseDate(t.Rows[0].ArchivedAt) ?? DateTime.UtcNow,
            };
            await _s._inventory.UpsertAsync(row, ct).ConfigureAwait(false);
            _probe.Add((movie, res));

            res.Status = TitleStatus.Migrated;
            res.Files = 1;
            res.Items = 1;
            res.Bytes = main.Bytes + sidecars.Sum(f => f.Bytes);
            if (copied > 0)
            {
                res.Warnings.Add($"user data of {copied} user(s) copied from the stub");
            }

            if (created && _o.RefreshMetadata)
            {
                await RefreshAsync(movie, res, replaceMetadata: false, ct).ConfigureAwait(false);
            }
        }

        private static bool IsSidecarOf(LtsFile main, LtsFile f)
        {
            var dir = Path.GetDirectoryName(main.Path);
            if (!string.Equals(Path.GetDirectoryName(f.Path), dir, StringComparison.Ordinal))
            {
                return false;
            }

            var stem = Path.GetFileNameWithoutExtension(main.Path);
            var name = Path.GetFileName(f.Path);
            return name.Length > stem.Length && name.StartsWith(stem, StringComparison.Ordinal) && name[stem.Length] is '.' or '-';
        }

        private Movie NewMovie(Title t, Guid id, string stsFile, LtsFile main, BaseItem? stubItem)
        {
            var meta = Merge(t, stubItem);
            var movie = new Movie
            {
                Id = id,
                Name = meta.Title ?? Path.GetFileNameWithoutExtension(stsFile),
                Path = main.Path,
                ParentId = t.Collection!.Id,
                IsInMixedFolder = t.IsLoose,
                Container = Path.GetExtension(main.Path).TrimStart('.').ToLowerInvariant(),
                Size = main.Bytes,
                DateModified = DateTime.UtcNow,
            };
            ApplyMeta(movie, meta);
            movie.DateCreated = meta.DateCreated ?? ParseDate(t.Rows[0].ArchivedAt) ?? DateTime.UtcNow;
            return movie;
        }

        // ------------------------------------------------------------ metadata of a recreated item

        /// <summary>The best metadata we have: the stub item in Jellyfin (enriched by its providers), then the stub NFO, then item_meta.</summary>
        private ArchiverrMeta Merge(Title t, BaseItem? stubItem)
        {
            var m = new ArchiverrMeta();
            var nfo = t.Stub?.Nfo;
            var meta = t.Meta;
            m.Title = stubItem?.Name ?? nfo?.Title ?? meta.Title;
            m.OriginalTitle = stubItem?.OriginalTitle ?? nfo?.OriginalTitle ?? meta.OriginalTitle;
            m.Year = stubItem?.ProductionYear ?? nfo?.Year ?? meta.Year;
            m.PremiereDate = stubItem?.PremiereDate ?? nfo?.PremiereDate ?? meta.PremiereDate;
            m.Overview = stubItem?.Overview ?? nfo?.Overview ?? meta.Overview;
            m.Tagline = stubItem?.Tagline ?? nfo?.Tagline ?? meta.Tagline;
            m.OfficialRating = stubItem?.OfficialRating ?? nfo?.OfficialRating ?? meta.OfficialRating;
            m.Rating = stubItem?.CommunityRating ?? nfo?.Rating ?? meta.Rating;
            m.RuntimeMinutes = stubItem?.RunTimeTicks is { } ticks ? (int)TimeSpan.FromTicks(ticks).TotalMinutes : nfo?.RuntimeMinutes ?? meta.RuntimeMinutes;
            m.Genres = stubItem?.Genres is { Length: > 0 } g ? [.. g] : nfo?.Genres is { Count: > 0 } ng ? ng : meta.Genres;
            m.Studios = stubItem?.Studios is { Length: > 0 } s ? [.. s] : nfo?.Studios is { Count: > 0 } ns ? ns : meta.Studios;
            m.DateCreated = nfo?.DateCreated ?? meta.DateCreated;
            foreach (var kv in ProviderIds(t, stubItem))
            {
                m.ProviderIds[kv.Key] = kv.Value;
            }

            return m;
        }

        private static void ApplyMeta(BaseItem item, ArchiverrMeta meta)
        {
            item.OriginalTitle = meta.OriginalTitle;
            item.ProductionYear = meta.Year;
            item.PremiereDate = meta.PremiereDate;
            item.Overview = meta.Overview;
            item.Tagline = meta.Tagline;
            item.OfficialRating = meta.OfficialRating;
            item.CommunityRating = meta.Rating is { } r ? (float)r : null;
            if (meta.RuntimeMinutes is { } min)
            {
                item.RunTimeTicks = TimeSpan.FromMinutes(min).Ticks;
            }

            item.Genres = [.. meta.Genres];
            item.Studios = [.. meta.Studios];
            FillProviderIds(item, meta.ProviderIds);
        }

        private static void FillProviderIds(BaseItem item, IReadOnlyDictionary<string, string> ids)
        {
            foreach (var (k, v) in ids)
            {
                if (!item.ProviderIds.ContainsKey(k))
                {
                    item.ProviderIds[k] = v;
                }
            }
        }

        private async Task ApplyArtworkAsync(BaseItem item, ArchiverrStub? stub, CancellationToken ct)
        {
            if (stub is null || stub.Artwork.Count == 0)
            {
                return;
            }

            var dir = item.GetInternalMetadataPath();
            Directory.CreateDirectory(dir);
            foreach (var (type, index, file) in stub.Artwork)
            {
                if (!Enum.TryParse<ImageType>(type, out var imageType) || item.GetImageInfo(imageType, index) is not null)
                {
                    continue;
                }

                var target = Path.Combine(dir, "jb-" + Path.GetFileName(file));
                File.Copy(file, target, true);
                var info = new FileInfo(target);
                item.SetImagePath(imageType, index, new FileSystemMetadata { FullName = target, Exists = true, LastWriteTimeUtc = info.LastWriteTimeUtc, Length = info.Length });
            }

            await Task.CompletedTask.ConfigureAwait(false);
        }

        private async Task RefreshAsync(BaseItem item, TitleResult res, bool replaceMetadata, CancellationToken ct)
        {
            try
            {
                var options = new MetadataRefreshOptions(new DirectoryService(_s._fileSystem))
                {
                    MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                    ImageRefreshMode = MetadataRefreshMode.FullRefresh,
                    ReplaceAllMetadata = replaceMetadata,
                    ReplaceAllImages = false,
                };
                await item.RefreshMetadata(options, ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // a refresh that cannot reach the providers must not undo the migration
            catch (Exception ex)
#pragma warning restore CA1031
            {
                res.Warnings.Add($"metadata refresh of '{item.Name}' failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Probes each migrated file once, sequentially, inside an explicit allowance of the gate (this async flow only), through the
        /// probe provider that a normal scan uses, so streams, runtime and chapters are persisted like after a scan.
        /// </summary>
        private async Task ProbeAllAsync(CancellationToken ct)
        {
            if (!_o.ProbeMedia || _probe.Count == 0)
            {
                return;
            }

            var probe = ActivatorUtilities.CreateInstance<ProbeProvider>(_s._services);
            var failed = 0;
            var n = 0;
            Log.LogInformation("Archiverr migration: probing {Count} migrated file(s) once (the archive disk is awake anyway)", _probe.Count);
            using (ArchiveGate.AllowLtsAccess("archiverr-migration"))
            {
                foreach (var (item, res) in _probe)
                {
                    ct.ThrowIfCancellationRequested();
                    _s.SetProgress("probing", n, _probe.Count);
                    n++;
                    try
                    {
                        var options = new MetadataRefreshOptions(new DirectoryService(_s._fileSystem)) { MetadataRefreshMode = MetadataRefreshMode.FullRefresh, ReplaceAllMetadata = false };
                        var update = await probe.FetchVideoInfo(item, options, ct).ConfigureAwait(false);
                        await item.UpdateToRepositoryAsync(update | ItemUpdateType.MetadataImport, ct).ConfigureAwait(false);
                    }
#pragma warning disable CA1031 // a file that cannot be probed is reported, the migration stands
                    catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                    {
                        failed++;
                        res.Warnings.Add($"probe of '{Path.GetFileName(item.Path)}' failed (no streams or runtime stored): {ex.Message}");
                        Log.LogWarning(ex, "Archiverr migration: probing {Path} failed", item.Path);
                    }

                    if (n % 25 == 0)
                    {
                        Log.LogInformation("Archiverr migration: probed {Done}/{Total} file(s), {Failed} failed", n, _probe.Count, failed);
                    }
                }
            }

            Log.LogInformation("Archiverr migration: probe finished, {Total} file(s), {Failed} failed", _probe.Count, failed);
            if (failed > 0)
            {
                _r.FollowUps.Add($"{failed} migrated file(s) could not be probed; they have no stored streams or runtime (they still play).");
            }
        }

        /// <summary>Gives a new item the user data that was kept for its provider ids when an earlier item was deleted.</summary>
        private static async Task ReattachAsync(BaseItem item, TitleResult res, CancellationToken ct)
        {
            try
            {
                await item.ReattachUserDataAsync(ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // watched state that cannot be restored is reported, the migration stands
            catch (Exception ex)
#pragma warning restore CA1031
            {
                res.Warnings.Add($"watched state of '{item.Name}' could not be restored from the kept user data: {ex.Message}");
            }
        }

        private int CopyUserData(BaseItem from, BaseItem to, CancellationToken ct)
        {
            var copied = 0;
            foreach (var user in _s._users.GetUsers())
            {
                var d = _s._userData.GetUserData(user, from);
                if (d is null || (!d.Played && d.PlayCount == 0 && d.PlaybackPositionTicks == 0 && !d.IsFavorite && d.Rating is null))
                {
                    continue;
                }

                var current = _s._userData.GetUserData(user, to);
                if (current is not null && (current.Played || current.IsFavorite || current.PlaybackPositionTicks > 0))
                {
                    continue; // user data that came back by provider id wins over the stub's
                }

                _s._userData.SaveUserData(
                    user,
                    to,
                    new UserItemData
                    {
                        Key = to.GetUserDataKeys()[0],
                        Played = d.Played,
                        PlayCount = d.PlayCount,
                        IsFavorite = d.IsFavorite,
                        PlaybackPositionTicks = d.PlaybackPositionTicks,
                        LastPlayedDate = d.LastPlayedDate,
                        Rating = d.Rating,
                        AudioStreamIndex = d.AudioStreamIndex,
                        SubtitleStreamIndex = d.SubtitleStreamIndex,
                    },
                    UserDataSaveReason.Import,
                    ct);
                copied++;
            }

            return copied;
        }

        private static DateTime? ParseDate(string? s)
            => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;

        /// <summary>Writes the Jellyboost marker into a folder (and creates the folder).</summary>
        /// <returns>The path of the marker when it was written now, else null.</returns>
        private string? EnsureMarker(string dir, bool always)
        {
            Directory.CreateDirectory(dir);
            var marker = Path.Combine(dir, ArchiveService.MarkerFileName);
            if (File.Exists(marker))
            {
                return null;
            }

            if (always || !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                File.WriteAllText(marker, string.Empty);
                return marker;
            }

            return null;
        }
    }
}
