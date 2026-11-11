using System.Net;
using Jellyboost.Discover.Clients;
using Jellyboost.Grab;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Grab;

/// <summary>
/// What jellyboost-grab has, wants and is downloading, and adding titles to it. Its title list is cached 30 s, its active
/// downloads 3 s. A series that is being fetched or is wanted is read in full (its seasons and episodes) with the list. It may be
/// left unconfigured; an unreachable service keeps its last data.
/// </summary>
public class GrabLibrary : IDisposable
{
    internal static readonly TimeSpan ListTtl = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan QueueTtl = TimeSpan.FromSeconds(3);

    /// <summary>The most series read in full on one refresh.</summary>
    internal const int MaxDetails = 60;

    private readonly IGrabClient _grab;
    private readonly ILogger<GrabLibrary> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<int, (DateTime At, GrabTitle Title)> _details = new();
    private Dictionary<string, GrabMedia> _map = new();
    private List<GrabTitleSummary> _titles = new();
    private List<GrabDownload> _downloads = new();
    private DateTime _listAt = DateTime.MinValue;
    private DateTime _queueAt = DateTime.MinValue;

    public GrabLibrary(IGrabClient grab, ILogger<GrabLibrary> logger)
    {
        _grab = grab;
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

    public static string Key(string mediaType, int tmdbId) => mediaType + ":" + tmdbId;

    /// <summary>"movie" or "tv" in Discover's words, from jellyboost-grab's "movie" or "series".</summary>
    public static string MediaTypeOf(string kind) => string.Equals(kind, "series", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";

    public static string KindOf(string mediaType) => mediaType == "movie" ? "movie" : "series";

    public void Invalidate()
    {
        _listAt = DateTime.MinValue;
        _queueAt = DateTime.MinValue;
    }

    public async Task<Dictionary<string, GrabMedia>> GetAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (now - _listAt < ListTtl && now - _queueAt < QueueTtl)
        {
            return _map;
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await RefreshAsync(ct).ConfigureAwait(false))
            {
                _map = Build(_titles, _downloads, _details.ToDictionary(d => d.Key, d => d.Value.Title));
            }

            return _map;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Reloads what is stale; true when something changed.</summary>
    private async Task<bool> RefreshAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (now - _listAt < ListTtl && now - _queueAt < QueueTtl)
        {
            return false;
        }

        if (!_grab.IsConfigured)
        {
            // keep nothing from a previous configuration
            _titles = new();
            _downloads = new();
            _details.Clear();
            _listAt = _queueAt = now;
            return true;
        }

        try
        {
            if (now - _listAt >= ListTtl)
            {
                _titles = (await _grab.GetTitlesAsync(null, null, null, ct).ConfigureAwait(false)).Where(t => t.TmdbId > 0).ToList();
                _listAt = now;
            }

            _downloads = (await _grab.GetDownloadsAsync(true, null, ct).ConfigureAwait(false)).Where(d => d.IsActive).ToList();
            _queueAt = now;
            await LoadDetailsAsync(now, ct).ConfigureAwait(false);
        }
        catch (GrabException e)
        {
            _logger.LogWarning("Jellyboost Discover: cannot read jellyboost-grab: {Message}", e.Message);

            // try again later, not on every poll
            _listAt = _listAt == DateTime.MinValue ? now - ListTtl + TimeSpan.FromSeconds(10) : _listAt;
            _queueAt = now + TimeSpan.FromSeconds(7);
        }

        return true;
    }

    /// <summary>Series that are being fetched or wanted are read in full: their seasons, and the numbers of the episodes being downloaded.</summary>
    private async Task LoadDetailsAsync(DateTime now, CancellationToken ct)
    {
        var downloading = _downloads.Select(d => d.TitleId).ToHashSet();
        var need = _titles.Where(t => t.IsSeries && (downloading.Contains(t.Id) || NeedsSeasons(t))).Select(t => t.Id).Take(MaxDetails).ToList();
        foreach (var gone in _details.Keys.Except(need).ToList())
        {
            _details.Remove(gone);
        }

        foreach (var id in need)
        {
            var known = _details.TryGetValue(id, out var d) ? d : default;
            var unknownEpisode = known.Title is not null && _downloads.Any(x => x.TitleId == id && x.EpisodeIds.Any(e => known.Title.Episodes.Items.All(i => i.Id != e)));
            if (known.Title is not null && now - known.At < ListTtl && !unknownEpisode)
            {
                continue;
            }

            if (await _grab.GetTitleAsync(id, ct).ConfigureAwait(false) is { } title)
            {
                _details[id] = (now, title);
            }
        }
    }

    private static bool NeedsSeasons(GrabTitleSummary t)
        => (t.Wanted || t.Episodes.Counts.Wanted > 0)
            && !(t.Episodes.Counts.OnDisk > 0 && (t.Episodes.Counts.OnDisk >= t.Episodes.Counts.Total || (t.Wanted && t.Episodes.Counts.Aired > 0 && t.Episodes.Counts.OnDisk >= t.Episodes.Counts.Aired)));

    /// <summary>Titles without a TMDB id are left out: nothing can show them.</summary>
    internal static Dictionary<string, GrabMedia> Build(IEnumerable<GrabTitleSummary> titles, IEnumerable<GrabDownload> downloads, IReadOnlyDictionary<int, GrabTitle>? details = null)
    {
        var byTitle = downloads.Where(d => d.IsActive).ToLookup(d => d.TitleId);
        var map = new Dictionary<string, GrabMedia>();
        foreach (var t in titles.Where(t => t.TmdbId > 0))
        {
            var series = t.IsSeries;
            var detail = details?.GetValueOrDefault(t.Id);
            var episodes = detail?.Episodes.Items.ToDictionary(e => e.Id) ?? new Dictionary<int, GrabEpisode>();
            var counts = detail?.Episodes.Counts ?? t.Episodes.Counts;
            var media = new GrabMedia
            {
                MediaType = MediaTypeOf(t.Kind),
                TmdbId = t.TmdbId,
                GrabId = t.Id,
                Wanted = t.Wanted,
                HasFile = series ? counts.OnDisk > 0 : t.HasFile,
                IsAvailable = series || t.Available,
                Episodes = counts,
                Seasons = detail?.Seasons.Where(s => s.Season > 0).OrderBy(s => s.Season).ToList() ?? new(),
                Searching = t.Searching,
                Queue = byTitle[t.Id].Select(d => new GrabQueueItem
                {
                    Download = d,
                    Episodes = d.EpisodeIds.Where(episodes.ContainsKey).Select(i => (episodes[i].Season, episodes[i].Episode)).ToList(),
                }).ToList(),
            };
            map[Key(media.MediaType, t.TmdbId)] = media;
        }

        return map;
    }

    /// <summary>The same title with its seasons, read in full when they are not already (a series nobody is fetching); unchanged when it cannot be read.</summary>
    public async Task<GrabMedia> WithSeasonsAsync(GrabMedia media, CancellationToken ct)
    {
        if (media.MediaType != "tv" || media.Seasons.Count > 0)
        {
            return media;
        }

        try
        {
            if (await _grab.GetTitleAsync(media.GrabId, ct).ConfigureAwait(false) is { } title)
            {
                return media.WithSeasons(title.Seasons.Where(s => s.Season > 0).OrderBy(s => s.Season).ToList());
            }
        }
        catch (GrabException e)
        {
            _logger.LogDebug("Jellyboost Discover: cannot read the seasons of title {Id}: {Message}", media.GrabId, e.Message);
        }

        return media;
    }

    // ---- requests ------------------------------------------------------------------------------

    /// <summary>Adds a movie and has it searched (or wants an existing one again).</summary>
    public async Task RequestMovieAsync(int tmdbId, string? requestedBy, CancellationToken ct)
    {
        await Wrap(async () =>
        {
            var existing = (await _grab.GetTitlesAsync("movie", tmdbId, null, ct).ConfigureAwait(false)).FirstOrDefault(t => t.TmdbId == tmdbId);
            if (existing is { HasFile: true })
            {
                throw new ServiceException(HttpStatusCode.Conflict, "This movie is already available.");
            }

            await _grab.RequestTitleAsync("movie", tmdbId, null, requestedBy, null, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        Invalidate();
    }

    /// <summary>
    /// Adds a series with only the requested seasons wanted (null = every season) and has them searched; on a series jellyboost-grab
    /// already has, wants those seasons too.
    /// </summary>
    public async Task RequestSeriesAsync(int tmdbId, IReadOnlyList<int>? seasons, string? requestedBy, CancellationToken ct)
    {
        await Wrap(() => _grab.RequestTitleAsync("series", tmdbId, seasons, requestedBy, null, ct)).ConfigureAwait(false);
        Invalidate();
    }

    /// <summary>
    /// Has jellyboost-grab search again for a wanted title and download the pick. A series: the given seasons, or the whole series
    /// when none are given.
    /// </summary>
    public async Task SearchAsync(GrabMedia media, IReadOnlyList<int>? seasons, CancellationToken ct)
    {
        await Wrap(async () =>
        {
            foreach (var season in SearchSeasons(media, seasons))
            {
                await _grab.SearchAsync(media.GrabId, season, null, true, ct).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        Invalidate();
    }

    /// <summary>The seasons to search: none for a movie or a whole series (one search), else each season once, in order.</summary>
    internal static List<int?> SearchSeasons(GrabMedia media, IReadOnlyList<int>? seasons)
        => media.MediaType == "movie" || seasons is not { Count: > 0 }
            ? new() { null }
            : seasons.Distinct().Order().Select(n => (int?)n).ToList();

    /// <summary>Runs a call, turning jellyboost-grab's failures into the messages Discover shows.</summary>
    internal static async Task Wrap(Func<Task> call)
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (GrabException e)
        {
            throw ServiceExceptionOf(e);
        }
    }

    internal static ServiceException ServiceExceptionOf(GrabException e) => e.Failure switch
    {
        GrabFailure.NotConfigured => new(HttpStatusCode.ServiceUnavailable, "Discover is not configured: set the jellyboost-grab URL and token in Dashboard > Jellyboost > Discover."),
        GrabFailure.Unauthorized => new(HttpStatusCode.ServiceUnavailable, "jellyboost-grab rejected the access token: check the token in Dashboard > Jellyboost > Discover."),
        GrabFailure.NotFound => new(HttpStatusCode.NotFound, e.Message),
        GrabFailure.Conflict => new(HttpStatusCode.Conflict, e.Message),
        GrabFailure.Unreachable => new(HttpStatusCode.BadGateway, e.Message),
        _ => new(HttpStatusCode.BadGateway, e.Message),
    };
}
