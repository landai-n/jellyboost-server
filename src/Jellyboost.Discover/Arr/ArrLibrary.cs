using System.Net;
using System.Text.Json.Nodes;
using Jellyboost.Discover.Clients;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Arr;

/// <summary>
/// What Radarr and Sonarr have, want and are downloading, and adding titles to them. Their
/// movie/series lists are cached 30 s, their download queues 3 s; while something downloads, they
/// are asked to refresh it from the download client every 10 s (they do it once a minute on their
/// own). Their running commands are read with the queue, to tell a search in progress from one
/// that found nothing. Either may be left unconfigured; an unreachable one keeps its last data.
/// </summary>
public class ArrLibrary : IDisposable
{
    internal static readonly TimeSpan ListTtl = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan QueueTtl = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan NudgeEvery = TimeSpan.FromSeconds(10);

    private readonly ILogger<ArrLibrary> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Source _radarr;
    private readonly Source _sonarr;
    private Dictionary<string, ArrMedia> _map = new();

    public ArrLibrary(ArrClient radarr, ArrClient sonarr, ILogger<ArrLibrary> logger)
    {
        Radarr = radarr;
        Sonarr = sonarr;
        _radarr = new Source(radarr);
        _sonarr = new Source(sonarr);
        _logger = logger;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _lock.Dispose();
        }
    }

    /// <summary>One instance's cached data.</summary>
    private sealed class Source
    {
        public Source(ArrClient client) => Client = client;

        public ArrClient Client { get; }
        public DateTime ListAt { get; set; } = DateTime.MinValue;
        public List<RadarrMovie> Movies { get; set; } = new();
        public List<SonarrSeries> Series { get; set; } = new();
        public DateTime QueueAt { get; set; } = DateTime.MinValue;
        public List<ArrQueueItem> Queue { get; set; } = new();
        public List<ArrCommand> Commands { get; set; } = new();
        public DateTime NudgedAt { get; set; } = DateTime.MinValue;

        public bool Fresh(DateTime now) => now - ListAt < ListTtl && now - QueueAt < QueueTtl;
    }

    public ArrClient Radarr { get; }

    public ArrClient Sonarr { get; }

    public static string Key(string mediaType, int tmdbId) => mediaType + ":" + tmdbId;

    public void Invalidate()
    {
        foreach (var s in new[] { _radarr, _sonarr })
        {
            s.ListAt = DateTime.MinValue;
            s.QueueAt = DateTime.MinValue;
        }
    }

    public ArrClient For(string mediaType) => mediaType == "movie" ? Radarr : Sonarr;

    public async Task<Dictionary<string, ArrMedia>> GetAsync(CancellationToken ct)
    {
        if (_radarr.Fresh(DateTime.UtcNow) && _sonarr.Fresh(DateTime.UtcNow))
        {
            return _map;
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var changed = await Task.WhenAll(RefreshAsync(_radarr, ct), RefreshAsync(_sonarr, ct)).ConfigureAwait(false);
            if (changed.Any(c => c))
            {
                var map = FromRadarr(_radarr.Movies, _radarr.Queue, _radarr.Commands);
                foreach (var kv in FromSonarr(_sonarr.Series, _sonarr.Queue, _sonarr.Commands))
                {
                    map[kv.Key] = kv.Value;
                }

                _map = map;
            }

            return _map;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Reloads what is stale; true when something was reloaded.</summary>
    private async Task<bool> RefreshAsync(Source s, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (s.Fresh(now))
        {
            return false;
        }

        if (!s.Client.Options.IsConfigured)
        {
            // keep nothing from a previous configuration
            s.Movies = new();
            s.Series = new();
            s.Queue = new();
            s.Commands = new();
            s.ListAt = s.QueueAt = now;
            return true;
        }

        try
        {
            if (now - s.ListAt >= ListTtl)
            {
                if (s.Client.Kind == ArrKind.Radarr)
                {
                    s.Movies = await s.Client.GetMoviesAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    s.Series = await s.Client.GetSeriesAsync(ct).ConfigureAwait(false);
                }

                s.ListAt = now;
            }

            s.Queue = await s.Client.GetQueueAsync(ct).ConfigureAwait(false);
            s.QueueAt = now;
        }
        catch (ServiceException e)
        {
            _logger.LogWarning("Jellyboost Discover: cannot read {Service}: {Message}", s.Client.Kind, e.Message);
            // try again later, not on every poll
            s.ListAt = s.ListAt == DateTime.MinValue ? now - ListTtl + TimeSpan.FromSeconds(10) : s.ListAt;
            s.QueueAt = now + TimeSpan.FromSeconds(7);
            return true;
        }

        try
        {
            s.Commands = await s.Client.GetCommandsAsync(ct).ConfigureAwait(false);
        }
        catch (ServiceException e)
        {
            // not fatal: titles then look searched only for a short while after a request
            _logger.LogDebug("Jellyboost Discover: cannot read {Service} commands: {Message}", s.Client.Kind, e.Message);
            s.Commands = new();
        }

        if (s.Queue.Count > 0 && now - s.NudgedAt >= NudgeEvery)
        {
            s.NudgedAt = now;
            try
            {
                // the queue's progress is what Radarr/Sonarr last read from the download client
                await s.Client.CommandAsync(new JsonObject { ["name"] = "RefreshMonitoredDownloads" }, ct).ConfigureAwait(false);
            }
            catch (ServiceException e)
            {
                _logger.LogDebug("Jellyboost Discover: {Service} did not refresh its downloads: {Message}", s.Client.Kind, e.Message);
            }
        }

        return true;
    }

    /// <summary>Search commands that may grab something (only those naming the title are matched).</summary>
    private static readonly HashSet<string> SearchCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "MoviesSearch", "MissingMoviesSearch", "SeriesSearch", "SeasonSearch", "EpisodeSearch", "MissingEpisodeSearch",
    };

    private static List<ArrCommand> ActiveSearches(IEnumerable<ArrCommand>? commands)
        => commands?.Where(c => c.Active && c.Name is not null && SearchCommands.Contains(c.Name)).ToList() ?? new();

    internal static Dictionary<string, ArrMedia> FromRadarr(IEnumerable<RadarrMovie> movies, IEnumerable<ArrQueueItem> queue, IEnumerable<ArrCommand>? commands = null)
    {
        var byId = queue.Where(q => q.MovieId is > 0).ToLookup(q => q.MovieId!.Value);
        var searched = ActiveSearches(commands).SelectMany(c => c.Body?.MovieIds ?? new()).ToHashSet();
        var map = new Dictionary<string, ArrMedia>();
        foreach (var m in movies.Where(m => m.TmdbId > 0))
        {
            map[Key("movie", m.TmdbId)] = new ArrMedia
            {
                MediaType = "movie",
                TmdbId = m.TmdbId,
                ArrId = m.Id,
                Monitored = m.Monitored,
                HasFile = m.HasFile,
                IsAvailable = m.IsAvailable,
                Added = m.Added,
                Queue = byId[m.Id].ToList(),
                Searching = searched.Contains(m.Id),
            };
        }

        return map;
    }

    /// <summary>Series without a TMDB id (old Sonarr, or unmatched) are left out: nothing can show them.</summary>
    /// <remarks>EpisodeSearch only names episodes: it is not tied to its series (it lasts seconds).</remarks>
    internal static Dictionary<string, ArrMedia> FromSonarr(IEnumerable<SonarrSeries> series, IEnumerable<ArrQueueItem> queue, IEnumerable<ArrCommand>? commands = null)
    {
        var byId = queue.Where(q => q.SeriesId is > 0).ToLookup(q => q.SeriesId!.Value);
        var searched = ActiveSearches(commands).Where(c => c.Body?.SeriesId is > 0).Select(c => c.Body!.SeriesId!.Value).ToHashSet();
        var map = new Dictionary<string, ArrMedia>();
        foreach (var s in series.Where(s => s.TmdbId > 0))
        {
            var seasons = s.Seasons
                .Where(x => x.SeasonNumber > 0)
                .OrderBy(x => x.SeasonNumber)
                .Select(x => new ArrSeason
                {
                    SeasonNumber = x.SeasonNumber,
                    Monitored = x.Monitored,
                    Files = x.Statistics?.EpisodeFileCount ?? 0,
                    Aired = x.Statistics?.EpisodeCount ?? 0,
                    Total = x.Statistics?.TotalEpisodeCount ?? 0,
                })
                .ToList();
            map[Key("tv", s.TmdbId)] = new ArrMedia
            {
                MediaType = "tv",
                TmdbId = s.TmdbId,
                ArrId = s.Id,
                Monitored = seasons.Any(x => x.Monitored),
                HasFile = seasons.Any(x => x.Files > 0),
                Added = s.Added,
                Seasons = seasons,
                Queue = byId[s.Id].ToList(),
                Searching = searched.Contains(s.Id),
            };
        }

        return map;
    }

    // ---- requests ------------------------------------------------------------------------------

    /// <summary>Adds a movie to Radarr and searches for it (or monitors and searches an existing one).</summary>
    public async Task RequestMovieAsync(int tmdbId, CancellationToken ct)
    {
        var o = Radarr.Options;
        var existing = await Radarr.FindAsync(tmdbId, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing["hasFile"]?.GetValue<bool>() == true)
            {
                throw new ServiceException(HttpStatusCode.Conflict, "This movie is already available.");
            }

            var id = existing["id"]!.GetValue<int>();
            if (existing["monitored"]?.GetValue<bool>() != true)
            {
                existing["monitored"] = true;
                await Radarr.UpdateAsync(id, existing, ct).ConfigureAwait(false);
            }

            await Radarr.CommandAsync(new JsonObject { ["name"] = "MoviesSearch", ["movieIds"] = new JsonArray(id) }, ct).ConfigureAwait(false);
        }
        else
        {
            RequireDefaults(Radarr);
            var lookup = await Radarr.LookupAsync(tmdbId, ct).ConfigureAwait(false);
            await Radarr.AddAsync(PrepareMovie(lookup, o), ct).ConfigureAwait(false);
        }

        Invalidate();
    }

    /// <summary>
    /// Adds a series to Sonarr with only the requested seasons monitored (null = every season) and
    /// searches for them; on a series Sonarr already has, monitors those seasons too and searches them.
    /// </summary>
    public async Task RequestSeriesAsync(int tvdbId, IReadOnlyList<int>? seasons, CancellationToken ct)
    {
        var o = Sonarr.Options;
        var existing = await Sonarr.FindAsync(tvdbId, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            var id = existing["id"]!.GetValue<int>();
            var wanted = MonitorSeasons(existing, seasons, keepMonitored: true);
            await Sonarr.UpdateAsync(id, existing, ct).ConfigureAwait(false);
            foreach (var season in wanted)
            {
                await Sonarr.CommandAsync(new JsonObject { ["name"] = "SeasonSearch", ["seriesId"] = id, ["seasonNumber"] = season }, ct).ConfigureAwait(false);
            }
        }
        else
        {
            RequireDefaults(Sonarr);
            var lookup = await Sonarr.LookupAsync(tvdbId, ct).ConfigureAwait(false);
            await Sonarr.AddAsync(PrepareSeries(lookup, o, seasons), ct).ConfigureAwait(false);
        }

        Invalidate();
    }

    /// <summary>
    /// Asks Radarr/Sonarr to search again for a wanted title. Sonarr: the monitored missing episodes
    /// of the given seasons, or of every season when none are given.
    /// </summary>
    public async Task SearchAsync(ArrMedia media, IReadOnlyList<int>? seasons, CancellationToken ct)
    {
        foreach (var command in SearchCommandsFor(media, seasons))
        {
            await For(media.MediaType).CommandAsync(command, ct).ConfigureAwait(false);
        }

        Invalidate();
    }

    internal static List<JsonObject> SearchCommandsFor(ArrMedia media, IReadOnlyList<int>? seasons)
    {
        if (media.MediaType == "movie")
        {
            return new() { new JsonObject { ["name"] = "MoviesSearch", ["movieIds"] = new JsonArray(media.ArrId) } };
        }

        if (seasons is not { Count: > 0 })
        {
            return new() { new JsonObject { ["name"] = "SeriesSearch", ["seriesId"] = media.ArrId } };
        }

        return seasons.Distinct().Order()
            .Select(n => new JsonObject { ["name"] = "SeasonSearch", ["seriesId"] = media.ArrId, ["seasonNumber"] = n })
            .ToList();
    }

    private static void RequireDefaults(ArrClient client)
    {
        var o = client.Options;
        if (o.QualityProfileId <= 0 || string.IsNullOrWhiteSpace(o.RootFolder))
        {
            throw new ServiceException(HttpStatusCode.ServiceUnavailable,
                $"Discover is not configured: choose the {client.Kind} quality profile and root folder in Dashboard > Jellyboost > Discover.");
        }
    }

    /// <summary>Radarr's lookup result, turned into the body that adds it and starts a search.</summary>
    internal static JsonObject PrepareMovie(JsonObject lookup, ArrInstanceOptions o)
    {
        lookup["qualityProfileId"] = o.QualityProfileId;
        lookup["rootFolderPath"] = o.RootFolder;
        lookup["monitored"] = true;
        lookup["minimumAvailability"] = string.IsNullOrWhiteSpace(o.MinimumAvailability) ? "released" : o.MinimumAvailability;
        lookup["addOptions"] = new JsonObject { ["searchForMovie"] = true, ["monitor"] = "movieOnly" };
        return lookup;
    }

    /// <summary>Sonarr's lookup result, turned into the body that adds it with only the requested seasons monitored.</summary>
    internal static JsonObject PrepareSeries(JsonObject lookup, ArrInstanceOptions o, IReadOnlyList<int>? seasons)
    {
        lookup["qualityProfileId"] = o.QualityProfileId;
        lookup["rootFolderPath"] = o.RootFolder;
        lookup["seasonFolder"] = true;
        // later seasons are monitored only when everything was asked for
        lookup["monitorNewItems"] = seasons is { Count: > 0 } ? "none" : "all";
        MonitorSeasons(lookup, seasons, keepMonitored: false);
        // no "monitor" option: Sonarr then follows the seasons' own monitored flags
        lookup["addOptions"] = new JsonObject { ["searchForMissingEpisodes"] = true, ["searchForCutoffUnmetEpisodes"] = false, ["ignoreEpisodesWithFiles"] = false };
        return lookup;
    }

    /// <summary>
    /// Sets the requested seasons (null/empty = every regular season) monitored and, unless
    /// <paramref name="keepMonitored"/>, every other one unmonitored; returns the requested seasons that exist.
    /// </summary>
    internal static List<int> MonitorSeasons(JsonObject series, IReadOnlyList<int>? seasons, bool keepMonitored)
    {
        var all = seasons is not { Count: > 0 };
        var wanted = new List<int>();
        foreach (var s in (series["seasons"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var n = s["seasonNumber"]?.GetValue<int>() ?? 0;
            var requested = n > 0 && (all || seasons!.Contains(n));
            if (requested)
            {
                wanted.Add(n);
            }

            s["monitored"] = requested || (keepMonitored && s["monitored"]?.GetValue<bool>() == true);
        }

        series["monitored"] = true;
        return wanted;
    }
}
