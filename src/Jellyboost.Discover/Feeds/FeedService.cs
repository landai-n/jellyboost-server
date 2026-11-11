using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Jellyboost.Abstractions;
using Jellyboost.Discover.Grab;
using Jellyboost.Discover.Clients;
using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Storage;
using Jellyboost.Discover.Tmdb;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Feeds;

/// <summary>Builds the rows shown in Jellyfin: fetch (cached), hydrate, overlay request/library status.</summary>
public class FeedService
{
    public const int PageSize = 20;

    private static readonly TimeSpan ListTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan DetailsTtl = TimeSpan.FromHours(24);

    private static readonly TimeSpan RecommendationsTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan ForYouTtl = TimeSpan.FromHours(1);
    private const int ForYouSize = 40;
    /// <summary>Recommendations looked up for watch providers at most, and per round.</summary>
    private const int MaxProviderChecks = 200;
    private const int ProviderBatch = 50;
    /// <summary>Concurrent TMDB calls for one list (TMDB allows about 50 requests per second).</summary>
    private const int TmdbParallelism = 12;

    private readonly TmdbClient _tmdb;
    private readonly GrabLibrary _grab;
    private readonly StateStore _store;
    private readonly LibraryIndex _library;
    private readonly PosterResolver _posters;
    private readonly Func<JellyboostDiscoverConfiguration> _config;
    private readonly IServerConfigurationManager _server;
    private readonly IUserMetadataLanguage _userLanguages;
    private readonly ILogger<FeedService> _logger;
    private readonly ConcurrentDictionary<string, (DateTime At, JellyboostDiscoverRowPage Page)> _lists = new();
    private readonly ConcurrentDictionary<string, (DateTime At, TmdbDetails Details)> _details = new();
    private readonly ConcurrentDictionary<string, (DateTime At, string? YouTubeId)> _trailers = new();
    private readonly ConcurrentDictionary<string, (DateTime At, List<TmdbResult> Results)> _recommendations = new();
    /// <summary>"user:type:owned:locale" -> the last list; kept on disk, refreshed in the background.</summary>
    private readonly ConcurrentDictionary<string, ForYouEntry> _forYou;
    /// <summary>Lists being computed, so concurrent requests share one computation.</summary>
    private readonly Dictionary<string, Task<JellyboostDiscoverRowPage>> _forYouRuns = new();
    private readonly WatchHistory _history;
    private readonly object _requestsLock = new();

    public FeedService(TmdbClient tmdb, GrabLibrary grab, StateStore store, LibraryIndex library, PosterResolver posters, WatchHistory history, Func<JellyboostDiscoverConfiguration> config, IServerConfigurationManager server, IUserMetadataLanguage userLanguages, ILogger<FeedService> logger)
    {
        _tmdb = tmdb;
        _history = history;
        _grab = grab;
        _store = store;
        _forYou = new(store.LoadForYou());
        _library = library;
        _posters = posters;
        _config = config;
        _server = server;
        _userLanguages = userLanguages;
        _logger = logger;
    }

    public void ClearCaches()
    {
        _lists.Clear();
        _details.Clear();
        _trailers.Clear();
        _recommendations.Clear();
        _forYou.Clear();
        _store.SaveForYou(new());
        _grab.Invalidate();
        _tmdb.InvalidateReference();
        _library.Invalidate();
        _posters.Clear();
    }

    /// <summary>Drop cached lists of one kind, e.g. after a task refreshed the underlying data.</summary>
    public void ClearLists(string kind)
    {
        foreach (var key in _lists.Keys.Where(k => k.StartsWith(kind + "-", StringComparison.Ordinal)))
        {
            _lists.TryRemove(key, out _);
        }
    }

    /// <summary>Household TMDB language (no user): the Discover setting, else Jellyfin's preferred metadata language.</summary>
    private string Locale => LocaleFor(null);

    /// <summary>
    /// TMDB language for a user: their metadata language, else the Discover setting, else Jellyfin's preferred metadata
    /// language, else English. Every cache key ends with it, so users reading different languages never share a list.
    /// </summary>
    internal string LocaleFor(string? jellyfinUserId)
        => ResolveLocale(
            jellyfinUserId is not null && Guid.TryParse(jellyfinUserId, out var id) && id != Guid.Empty ? _userLanguages.GetMetadataLanguage(id) : null,
            _config().MetadataLanguage,
            _server.Configuration.PreferredMetadataLanguage);

    /// <summary>The first language set among the user's, the Discover setting and the server's; else English.</summary>
    internal static string ResolveLocale(string? user, string? discover, string? server)
        => new[] { user, discover, server }.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "en";

    public static string NormalizeUserId(string id) => id.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    /// <summary>Everyone when no user is listed.</summary>
    public bool CanRequest(string jellyfinUserId)
    {
        var allowed = _config().RequestUsers;
        return allowed.Count == 0 || allowed.Any(u => NormalizeUserId(u) == NormalizeUserId(jellyfinUserId));
    }

    public async Task<JellyboostDiscoverRowsResponse> GetRowsAsync(string jellyfinUserId, CancellationToken ct)
    {
        var cfg = _config();
        var services = cfg.EffectiveServices().Where(s => s.Enabled).ToDictionary(s => s.ProviderId);
        var catalog = _store.LoadCatalog();
        var top10 = _store.LoadTop10();

        var rows = new List<JellyboostDiscoverRowInfo>();
        foreach (var r in cfg.EffectiveRows())
        {
            if (!r.Enabled || !services.TryGetValue(r.ProviderId, out var service))
            {
                continue;
            }

            // hide rows that would be empty until their background task has run
            if (r.Kind == RowKinds.Top10 && (r.ProviderId != 8 || top10.Entries.Count == 0))
            {
                continue;
            }

            if (r.Kind == RowKinds.Recent && !(r.MediaType == "all"
                    ? CatalogTracker.HasBaseline(catalog, r.ProviderId, "movie") || CatalogTracker.HasBaseline(catalog, r.ProviderId, "tv")
                    : CatalogTracker.HasBaseline(catalog, r.ProviderId, r.MediaType)))
            {
                continue;
            }

            rows.Add(new JellyboostDiscoverRowInfo
            {
                Id = r.Id,
                Kind = r.Kind,
                ProviderId = r.ProviderId,
                ProviderName = service.Name,
                MediaType = r.MediaType,
            });
        }

        return new JellyboostDiscoverRowsResponse
        {
            Rows = rows,
            Services = await ServicesAsync(cfg, ct).ConfigureAwait(false),
            Home = new JellyboostDiscoverHomeInfo { Show = cfg.ShowOnHome, Position = cfg.HomePosition, Recommendations = cfg.RecommendationsOnHome },
            CanRequest = CanRequest(jellyfinUserId),
            Recommendations = cfg.RecommendationsInDiscover,
            Region = cfg.Region,
        };
    }

    /// <summary>
    /// The media type a row serves when the user asks for <paramref name="type"/>: a "both" row narrows
    /// to it; a movies-only or series-only row only serves its own type (null = nothing to show).
    /// </summary>
    internal static string? RowType(string rowType, string? type)
    {
        if (type is null)
        {
            return rowType;
        }

        if (type is not ("movie" or "tv"))
        {
            return null;
        }

        return rowType == "all" || rowType == type ? type : null;
    }

    public async Task<JellyboostDiscoverRowPage?> GetRowPageAsync(string rowId, int page, string? type, string? jellyfinUserId, CancellationToken ct)
    {
        var cfg = _config();
        var configured = cfg.EffectiveRows().FirstOrDefault(r => r.Id == rowId && r.Enabled);
        if (configured is null)
        {
            return null;
        }

        var effective = RowType(configured.MediaType, type);
        if (effective is null)
        {
            return new JellyboostDiscoverRowPage();
        }

        // same row, narrowed to one media type (the configured row is shared: copy it)
        var row = new JellyboostDiscoverRowConfig { Kind = configured.Kind, ProviderId = configured.ProviderId, MediaType = effective, Enabled = true };
        page = Math.Max(1, page);
        var locale = LocaleFor(jellyfinUserId);
        var key = $"{configured.Id}|{effective}|{page}|{locale}";
        JellyboostDiscoverRowPage raw;
        if (_lists.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < ListTtl)
        {
            raw = hit.Page;
        }
        else
        {
            raw = row.Kind switch
            {
                RowKinds.Top10 => await Top10PageAsync(row, locale, ct).ConfigureAwait(false),
                RowKinds.Recent => await RecentPageAsync(row, page, locale, cfg, ct).ConfigureAwait(false),
                _ => await DiscoverPageAsync(row, page, locale, cfg, ct).ConfigureAwait(false),
            };
            _lists[key] = (DateTime.UtcNow, raw);
        }

        var grab = await _grab.GetAsync(ct).ConfigureAwait(false);
        return new JellyboostDiscoverRowPage
        {
            Items = await _posters.ApplyAsync(StatusOverlay.Apply(raw.Items, grab, _library.Get()), jellyfinUserId, ct).ConfigureAwait(false),
            Page = raw.Page,
            TotalPages = raw.TotalPages,
            Week = raw.Week,
        };
    }

    /// <summary>Enabled services in configured order, with their TMDB logos.</summary>
    private async Task<List<JellyboostDiscoverServiceInfo>> ServicesAsync(JellyboostDiscoverConfiguration cfg, CancellationToken ct)
    {
        Dictionary<int, string?> logos = new();
        try
        {
            logos = (await _tmdb.GetProvidersAsync(cfg.Region, ct).ConfigureAwait(false))
                .GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().LogoPath);
        }
        catch (ServiceException e)
        {
            _logger.LogDebug("Jellyboost Discover: no provider logos: {Message}", e.Message);
        }

        return cfg.EffectiveServices()
            .Where(s => s.Enabled)
            .GroupBy(s => s.ProviderId).Select(g => g.First())
            .Select(s => new JellyboostDiscoverServiceInfo { ProviderId = s.ProviderId, Name = s.Name, LogoPath = logos.GetValueOrDefault(s.ProviderId) })
            .ToList();
    }

    public async Task<List<JellyboostDiscoverGenreInfo>> GetGenresAsync(string mediaType, string? jellyfinUserId, CancellationToken ct)
    {
        var genres = await _tmdb.GetGenresAsync(mediaType, LocaleFor(jellyfinUserId), ct).ConfigureAwait(false);
        return genres
            .Where(g => !string.IsNullOrWhiteSpace(g.Name))
            .Select(g => new JellyboostDiscoverGenreInfo { Id = g.Id, Name = g.Name! })
            .OrderBy(g => g.Name, StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreCase))
            .ToList();
    }

    /// <summary>TMDB discover parameters for browsing a provider's whole catalogue.</summary>
    internal static Dictionary<string, string> CatalogQuery(int providerId, string mediaType, string sort, int? genre, int page, JellyboostDiscoverConfiguration cfg, DateTime today, string language)
    {
        var movie = mediaType == "movie";
        var q = new Dictionary<string, string>
        {
            ["page"] = page.ToString(CultureInfo.InvariantCulture),
            ["language"] = language,
            ["watch_region"] = cfg.Region,
            ["with_watch_providers"] = providerId.ToString(CultureInfo.InvariantCulture),
        };
        switch (sort)
        {
            case CatalogSorts.Recent:
                q["sort_by"] = movie ? "primary_release_date.desc" : "first_air_date.desc";
                // announced titles have a future date: only what is already out
                q[movie ? "primary_release_date.lte" : "first_air_date.lte"] = Day(today);
                q["vote_count.gte"] = Math.Max(0, cfg.MinVoteCount).ToString(CultureInfo.InvariantCulture);
                break;
            case CatalogSorts.Rated:
                q["sort_by"] = "vote_average.desc";
                q["vote_count.gte"] = movie ? "300" : "150";
                break;
            default:
                q["sort_by"] = "popularity.desc";
                break;
        }

        if (genre is > 0)
        {
            q["with_genres"] = genre.Value.ToString(CultureInfo.InvariantCulture);
        }

        return q;
    }

    /// <summary>One page of a provider's whole catalogue; null when the provider or parameters are not allowed.</summary>
    public async Task<JellyboostDiscoverRowPage?> GetCatalogPageAsync(int providerId, string mediaType, string sort, int? genre, int page, string? jellyfinUserId, CancellationToken ct)
    {
        var cfg = _config();
        if (mediaType is not ("movie" or "tv") || !CatalogSorts.All.Contains(sort)
            || !cfg.EffectiveServices().Any(s => s.Enabled && s.ProviderId == providerId))
        {
            return null;
        }

        page = Math.Clamp(page, 1, 500); // TMDB never serves past page 500
        var locale = LocaleFor(jellyfinUserId);
        var key = $"catalog-{providerId}-{mediaType}-{sort}-{genre}|{page}|{locale}";
        JellyboostDiscoverRowPage raw;
        if (_lists.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < ListTtl)
        {
            raw = hit.Page;
        }
        else
        {
            var res = await _tmdb.DiscoverAsync(mediaType, CatalogQuery(providerId, mediaType, sort, genre, page, cfg, DateTime.UtcNow.Date, locale), ct).ConfigureAwait(false);
            raw = new JellyboostDiscoverRowPage
            {
                Items = res.Results.Select(r => ToItem(r, mediaType)).ToList(),
                Page = page,
                TotalPages = Math.Clamp(res.TotalPages, 1, 500),
            };
            _lists[key] = (DateTime.UtcNow, raw);
        }

        var grab = await _grab.GetAsync(ct).ConfigureAwait(false);
        return new JellyboostDiscoverRowPage
        {
            Items = await _posters.ApplyAsync(StatusOverlay.Apply(raw.Items, grab, _library.Get()), jellyfinUserId, ct).ConfigureAwait(false),
            Page = raw.Page,
            TotalPages = raw.TotalPages,
        };
    }

    /// <summary>
    /// Movies or series matching a text in the user's language, whatever service streams them (or none):
    /// anything can be requested. Blank text gives an empty page; null when the media type is not allowed.
    /// </summary>
    public async Task<JellyboostDiscoverRowPage?> SearchAsync(string text, string mediaType, int page, string? jellyfinUserId, CancellationToken ct)
    {
        if (mediaType is not ("movie" or "tv"))
        {
            return null;
        }

        text = text.Trim();
        if (text.Length == 0)
        {
            return new JellyboostDiscoverRowPage();
        }

        page = Math.Clamp(page, 1, 500);
        var res = await _tmdb.SearchTitlesAsync(mediaType, text, LocaleFor(jellyfinUserId), page, ct).ConfigureAwait(false);
        var grab = await _grab.GetAsync(ct).ConfigureAwait(false);
        return new JellyboostDiscoverRowPage
        {
            Items = await _posters.ApplyAsync(StatusOverlay.Apply(res.Results.Where(r => r.Id > 0).Select(r => ToItem(r, mediaType)), grab, _library.Get()), jellyfinUserId, ct).ConfigureAwait(false),
            Page = page,
            TotalPages = Math.Clamp(res.TotalPages, 1, 500),
        };
    }

    private static string Day(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static Dictionary<string, string> DiscoverQuery(JellyboostDiscoverRowConfig row, string mediaType, int page, JellyboostDiscoverConfiguration cfg, DateTime today, string language)
    {
        var (gteKey, lteKey) = mediaType == "movie"
            ? ("primary_release_date.gte", "primary_release_date.lte")
            : ("first_air_date.gte", "first_air_date.lte");
        var days = row.Kind == RowKinds.Popular ? 730 : Math.Max(1, cfg.NewReleaseDays);
        return new Dictionary<string, string>
        {
            ["page"] = page.ToString(CultureInfo.InvariantCulture),
            ["language"] = language,
            ["watch_region"] = cfg.Region,
            ["with_watch_providers"] = row.ProviderId.ToString(CultureInfo.InvariantCulture),
            ["sort_by"] = "popularity.desc",
            [gteKey] = Day(today.AddDays(-days)),
            [lteKey] = Day(today),
            ["vote_count.gte"] = Math.Max(0, cfg.MinVoteCount).ToString(CultureInfo.InvariantCulture),
        };
    }

    internal static JellyboostDiscoverItem ToItem(TmdbResult r, string mediaType) => new()
    {
        TmdbId = r.Id,
        MediaType = mediaType,
        Title = r.DisplayTitle,
        Year = JellyboostDiscoverItem.YearOf(r.Date),
        PosterPath = r.PosterPath,
        BackdropPath = r.BackdropPath,
        Overview = r.Overview,
        VoteAverage = r.VoteAverage > 0 ? r.VoteAverage : null,
        Popularity = r.Popularity,
    };

    private async Task<JellyboostDiscoverRowPage> DiscoverPageAsync(JellyboostDiscoverRowConfig row, int page, string locale, JellyboostDiscoverConfiguration cfg, CancellationToken ct)
    {
        var types = row.MediaType == "all" ? new[] { "movie", "tv" } : new[] { row.MediaType };
        var today = DateTime.UtcNow.Date;
        var pages = await Task.WhenAll(types.Select(async t =>
        {
            var res = await _tmdb.DiscoverAsync(t, DiscoverQuery(row, t, page, cfg, today, locale), ct).ConfigureAwait(false);
            return (Type: t, Res: res);
        })).ConfigureAwait(false);

        // both lists are popularity-sorted: merge them so movies and series interleave fairly
        var items = pages
            .SelectMany(p => p.Res.Results.Select(r => ToItem(r, p.Type)))
            .OrderByDescending(i => i.Popularity)
            .ToList();
        return new JellyboostDiscoverRowPage
        {
            Items = items,
            Page = page,
            TotalPages = Math.Max(1, pages.Max(p => p.Res.TotalPages)),
        };
    }

    private async Task<JellyboostDiscoverRowPage> Top10PageAsync(JellyboostDiscoverRowConfig row, string locale, CancellationToken ct)
    {
        var snap = _store.LoadTop10();
        var entries = Top10Entries(snap, row.MediaType);
        var items = await HydrateAsync(entries.Select(e => (e.MediaType, e.TmdbId!.Value)).ToList(), locale, ct).ConfigureAwait(false);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not null)
            {
                items[i]!.Rank = entries[i].Rank;
            }
        }

        return new JellyboostDiscoverRowPage { Items = items.OfType<JellyboostDiscoverItem>().ToList(), Week = snap.Week };
    }

    /// <summary>
    /// The matched entries of a Top 10 row, best rank first. Netflix ranks each season of a show on its own
    /// (Lupin parts 1 to 4 at once), all one TMDB show: it is shown once, at its best place, and the ranks are
    /// renumbered so the row reads 1, 2, 3...
    /// </summary>
    internal static List<Top10Entry> Top10Entries(Top10Snapshot snap, string mediaType)
    {
        var entries = snap.Entries
            .Where(e => e.TmdbId is not null && (mediaType == "all" || e.MediaType == mediaType))
            .OrderBy(e => e.Rank).ThenBy(e => e.MediaType)
            .DistinctBy(e => (e.MediaType, e.TmdbId))
            .ToList();
        if (mediaType != "all")
        {
            return entries.Select((e, i) => new Top10Entry { MediaType = e.MediaType, Rank = i + 1, ShowTitle = e.ShowTitle, SeasonTitle = e.SeasonTitle, TmdbId = e.TmdbId }).ToList();
        }

        // movies and series each have their own ranking: renumber each
        var next = new Dictionary<string, int>(StringComparer.Ordinal);
        return entries.Select(e => new Top10Entry { MediaType = e.MediaType, Rank = next[e.MediaType] = next.GetValueOrDefault(e.MediaType) + 1, ShowTitle = e.ShowTitle, SeasonTitle = e.SeasonTitle, TmdbId = e.TmdbId }).ToList();
    }

    private async Task<JellyboostDiscoverRowPage> RecentPageAsync(JellyboostDiscoverRowConfig row, int page, string locale, JellyboostDiscoverConfiguration cfg, CancellationToken ct)
    {
        var catalog = _store.LoadCatalog();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var types = row.MediaType == "all" ? new[] { "movie", "tv" } : new[] { row.MediaType };
        var all = types
            .SelectMany(t => CatalogTracker.Recent(catalog, row.ProviderId, t, cfg.RecentlyAddedDays, today).Select(x => (Type: t, x.TmdbId, x.FirstSeen)))
            .OrderByDescending(x => x.FirstSeen)
            .ToList();
        var slice = all.Skip((page - 1) * PageSize).Take(PageSize).Select(x => (x.Type, x.TmdbId)).ToList();
        var items = await HydrateAsync(slice, locale, ct).ConfigureAwait(false);
        return new JellyboostDiscoverRowPage
        {
            Items = items.OfType<JellyboostDiscoverItem>().ToList(),
            Page = page,
            TotalPages = Math.Max(1, (all.Count + PageSize - 1) / PageSize),
        };
    }

    private async Task<TmdbDetails?> CachedDetailsAsync(string mediaType, int tmdbId, string locale, CancellationToken ct)
    {
        var key = $"{locale}:{mediaType}:{tmdbId}";
        if (_details.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < DetailsTtl)
        {
            return hit.Details;
        }

        try
        {
            var d = await _tmdb.DetailsAsync(mediaType, tmdbId, locale, ct).ConfigureAwait(false);
            _details[key] = (DateTime.UtcNow, d);
            return d;
        }
        catch (ServiceException e) when (e.Status == HttpStatusCode.NotFound)
        {
            _logger.LogDebug("Jellyboost Discover: no details for {Type} {Id}: {Message}", mediaType, tmdbId, e.Message);
            return null;
        }
    }

    /// <summary>Looks titles up in the user's language; keeps order, null where the lookup failed.</summary>
    private async Task<List<JellyboostDiscoverItem?>> HydrateAsync(IReadOnlyList<(string Type, int TmdbId)> ids, string locale, CancellationToken ct)
    {
        var result = new JellyboostDiscoverItem?[ids.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, ids.Count), new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (i, token) =>
        {
            var d = await CachedDetailsAsync(ids[i].Type, ids[i].TmdbId, locale, token).ConfigureAwait(false);
            result[i] = d is null ? null : ToItem(d, ids[i].Type);
        }).ConfigureAwait(false);
        return result.ToList();
    }

    /// <summary>
    /// "Recommended for you": TMDB's recommendations for what the user watched lately, merged by
    /// <see cref="Recommender"/>. <paramref name="owned"/>: unwatched titles of the library the user
    /// can see; otherwise titles not in the library (missing or requested). Type: movie, tv or all.
    /// </summary>
    /// <remarks>
    /// The last list is returned at once, even when the user watched something since or it is over
    /// <see cref="ForYouTtl"/> old; a fresh one is then computed in the background (TMDB lookups for
    /// dozens of titles take seconds). Only a user's very first list is waited for.
    /// </remarks>
    public async Task<JellyboostDiscoverRowPage> GetRecommendationsAsync(string jellyfinUserId, string type, bool owned, CancellationToken ct)
    {
        var history = _history.Get(jellyfinUserId);
        var locale = LocaleFor(jellyfinUserId);
        var cacheKey = $"{NormalizeUserId(jellyfinUserId)}:{type}:{owned}:{locale}";
        JellyboostDiscoverRowPage page;
        if (_forYou.TryGetValue(cacheKey, out var hit))
        {
            if (hit.Signature != history.Signature || DateTime.UtcNow - hit.At >= ForYouTtl)
            {
                _ = RefreshRecommendations(cacheKey, jellyfinUserId, type, owned, locale);
            }

            page = hit.Page;
        }
        else
        {
            page = await RefreshRecommendations(cacheKey, jellyfinUserId, type, owned, locale).WaitAsync(ct).ConfigureAwait(false);
        }

        // today's statuses (a title requested since may be there now), minus what was watched since
        var fresh = StatusOverlay.Apply(page.Items, await _grab.GetAsync(ct).ConfigureAwait(false), _library.Get())
            .Where(i => !history.Watched.Contains(GrabLibrary.Key(i.MediaType, i.TmdbId)));
        var shown = (owned ? fresh : fresh.Where(i => i.Status is ItemStatus.Missing or ItemStatus.Requested)).ToList();
        return new JellyboostDiscoverRowPage { Items = await _posters.ApplyAsync(shown, jellyfinUserId, ct).ConfigureAwait(false) };
    }

    /// <summary>Computes a list (or joins the computation already running) and stores it.</summary>
    private Task<JellyboostDiscoverRowPage> RefreshRecommendations(string cacheKey, string jellyfinUserId, string type, bool owned, string locale)
    {
        lock (_forYouRuns)
        {
            if (_forYouRuns.TryGetValue(cacheKey, out var running))
            {
                return running;
            }

            var run = RunAsync();
            _forYouRuns[cacheKey] = run;
            return run;
        }

        async Task<JellyboostDiscoverRowPage> RunAsync()
        {
            await Task.Yield();
            try
            {
                var history = _history.Get(jellyfinUserId);
                var page = await ComputeRecommendationsAsync(jellyfinUserId, type, owned, locale, history, CancellationToken.None).ConfigureAwait(false);
                _forYou[cacheKey] = new ForYouEntry { At = DateTime.UtcNow, Signature = history.Signature, Page = page };
                _store.SaveForYou(new Dictionary<string, ForYouEntry>(_forYou));
                return page;
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Jellyboost Discover: recommendations for {Key} failed", cacheKey);
                return _forYou.TryGetValue(cacheKey, out var old) ? old.Page : new JellyboostDiscoverRowPage();
            }
            finally
            {
                lock (_forYouRuns)
                {
                    _forYouRuns.Remove(cacheKey);
                }
            }
        }
    }

    private async Task<JellyboostDiscoverRowPage> ComputeRecommendationsAsync(string jellyfinUserId, string type, bool owned, string locale, History history, CancellationToken ct)
    {
        var seeds = history.Seeds.Where(s => type == "all" || s.MediaType == type).ToList();
        var lists = new List<TmdbResult>[seeds.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, seeds.Count), new ParallelOptions { MaxDegreeOfParallelism = TmdbParallelism, CancellationToken = ct }, async (i, token) =>
        {
            lists[i] = await CachedRecommendationsAsync(seeds[i].MediaType, seeds[i].TmdbId, locale, token).ConfigureAwait(false);
        }).ConfigureAwait(false);

        // recommendations are of the seed's own type
        var results = new Dictionary<string, (TmdbResult Result, string Type)>();
        var recsBySeed = new Dictionary<string, List<string>>();
        for (var i = 0; i < seeds.Count; i++)
        {
            var keys = new List<string>();
            foreach (var r in lists[i])
            {
                var key = GrabLibrary.Key(seeds[i].MediaType, r.Id);
                results.TryAdd(key, (r, seeds[i].MediaType));
                keys.Add(key);
            }

            recsBySeed[seeds[i].Key] = keys;
        }

        var grab = await _grab.GetAsync(ct).ConfigureAwait(false);
        var library = _library.Get();
        // every match in the library is cheap to find; the others cost a provider lookup each
        var eligible = new List<JellyboostDiscoverItem>();
        var archived = new HashSet<JellyboostDiscoverItem>();
        foreach (var c in Recommender.Rank(seeds, recsBySeed, history.Watched))
        {
            if (!owned && eligible.Count >= MaxProviderChecks)
            {
                break;
            }

            var inLibrary = library.TryGetValue(c.Key, out var jellyfinId);
            if (owned != inLibrary || (owned && !_history.CanSee(jellyfinUserId, jellyfinId!)))
            {
                continue;
            }

            var (result, mediaType) = results[c.Key];
            var item = StatusOverlay.Apply(new[] { ToItem(result, mediaType) }, grab, library)[0];
            if (!owned && item.Status is not (ItemStatus.Missing or ItemStatus.Requested))
            {
                continue;
            }

            item.Because = c.Because;
            item.BecauseFavorite = c.BecauseFavorite;
            if (owned && _history.IsArchived(jellyfinId!))
            {
                archived.Add(item);
            }

            eligible.Add(item);
        }

        // a few cards per watched title, then the rest, archived titles last; not in the library: only what streams on our services
        eligible = Recommender.Diversify(eligible, i => i.Because ?? string.Empty, archived.Contains, Recommender.MaxPerSource);
        var items = owned
            ? eligible.Take(ForYouSize).ToList()
            : Recommender.Diversify(await OnOurServicesAsync(eligible, locale, ct).ConfigureAwait(false), i => i.Because ?? string.Empty, Recommender.MaxPerSource);

        return new JellyboostDiscoverRowPage { Items = items };
    }

    /// <summary>
    /// The titles (best first, up to <see cref="ForYouSize"/>) that stream on an enabled service in the
    /// configured region, from their TMDB watch providers (details are cached 24 h). Checked in
    /// batches, so a good list rarely needs more than a couple of rounds of lookups.
    /// </summary>
    private async Task<List<JellyboostDiscoverItem>> OnOurServicesAsync(List<JellyboostDiscoverItem> candidates, string locale, CancellationToken ct)
    {
        var cfg = _config();
        var services = cfg.EffectiveServices().Where(s => s.Enabled).Select(s => s.ProviderId).ToHashSet();
        var kept = new List<JellyboostDiscoverItem>();
        for (var start = 0; start < candidates.Count && kept.Count < ForYouSize; start += ProviderBatch)
        {
            var batch = candidates.Skip(start).Take(ProviderBatch).ToList();
            var streams = new bool[batch.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, batch.Count), new ParallelOptions { MaxDegreeOfParallelism = TmdbParallelism, CancellationToken = ct }, async (i, token) =>
            {
                var d = await CachedDetailsAsync(batch[i].MediaType, batch[i].TmdbId, locale, token).ConfigureAwait(false);
                streams[i] = d is not null && d.Flatrate(cfg.Region).Any(p => services.Contains(p.Id));
            }).ConfigureAwait(false);
            kept.AddRange(batch.Where((_, i) => streams[i]));
        }

        return kept.Take(ForYouSize).ToList();
    }

    private async Task<List<TmdbResult>> CachedRecommendationsAsync(string mediaType, int tmdbId, string locale, CancellationToken ct)
    {
        var key = $"{locale}:{mediaType}:{tmdbId}";
        if (_recommendations.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < RecommendationsTtl)
        {
            return hit.Results;
        }

        try
        {
            var page = await _tmdb.RecommendationsAsync(mediaType, tmdbId, locale, ct).ConfigureAwait(false);
            var results = page.Results.Where(r => r.Id > 0).ToList();
            if (page.TotalPages > 1)
            {
                // a second page gives niche titles more chances to be in the library or on our services
                try
                {
                    var more = await _tmdb.RecommendationsAsync(mediaType, tmdbId, locale, ct, page: 2).ConfigureAwait(false);
                    var ids = results.Select(r => r.Id).ToHashSet();
                    results.AddRange(more.Results.Where(r => r.Id > 0 && ids.Add(r.Id)));
                }
                catch (ServiceException e)
                {
                    _logger.LogDebug("Jellyboost Discover: no second page of recommendations for {Type} {Id}: {Message}", mediaType, tmdbId, e.Message);
                }
            }

            _recommendations[key] = (DateTime.UtcNow, results);
            return results;
        }
        catch (ServiceException e)
        {
            _logger.LogDebug("Jellyboost Discover: no recommendations for {Type} {Id}: {Message}", mediaType, tmdbId, e.Message);
            return new();
        }
    }

    /// <summary>The YouTube id of a title's trailer for hover previews (see <see cref="TrailerChoice"/>), else null.</summary>
    public async Task<string?> GetTrailerAsync(string mediaType, int tmdbId, string? jellyfinUserId, CancellationToken ct)
    {
        var language = TrailerChoice.Language(LocaleFor(jellyfinUserId));
        var key = $"{language}:{mediaType}:{tmdbId}";
        if (_trailers.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < DetailsTtl)
        {
            return hit.YouTubeId;
        }

        try
        {
            var videos = await _tmdb.VideosAsync(mediaType, tmdbId, language == "en" ? "en,null" : $"{language},en,null", ct).ConfigureAwait(false);
            var id = TrailerChoice.Pick(videos?.Results ?? new(), language);
            _trailers[key] = (DateTime.UtcNow, id);
            return id;
        }
        catch (ServiceException e) when (e.Status == HttpStatusCode.NotFound)
        {
            _trailers[key] = (DateTime.UtcNow, null);
            return null;
        }
    }

    public async Task<JellyboostDiscoverDetailsResponse?> GetDetailsAsync(string mediaType, int tmdbId, string? jellyfinUserId, CancellationToken ct)
    {
        var d = await CachedDetailsAsync(mediaType, tmdbId, LocaleFor(jellyfinUserId), ct).ConfigureAwait(false);
        if (d is null)
        {
            return null;
        }

        var grab = await _grab.GetAsync(ct).ConfigureAwait(false);
        var library = _library.Get();
        var item = (await _posters.ApplyAsync(StatusOverlay.Apply(new[] { ToItem(d, mediaType) }, grab, library), jellyfinUserId, ct).ConfigureAwait(false))[0];
        var seasonsOf = mediaType == "tv" && grab.TryGetValue(GrabLibrary.Key("tv", tmdbId), out var known) ? await _grab.WithSeasonsAsync(known, ct).ConfigureAwait(false) : null;

        var cfg = _config();
        // only the services Discover is configured for, with their configured names
        // (TMDB also lists "Amazon Channel" / "with Ads" variants, which are noise here)
        var serviceNames = cfg.EffectiveServices().Where(s => s.Enabled).GroupBy(s => s.ProviderId).ToDictionary(g => g.Key, g => g.First().Name);
        var seasons = d.Seasons?.Where(s => s.SeasonNumber > 0).OrderBy(s => s.SeasonNumber).ToList() ?? new();
        var seasonStatus = mediaType == "tv"
            ? SeasonStatuses(seasons, seasonsOf, item.JellyfinId is { } jf ? _library.SeasonEpisodes(jf) : new())
            : new();
        return new JellyboostDiscoverDetailsResponse
        {
            Item = item,
            Tagline = string.IsNullOrWhiteSpace(d.Tagline) ? null : d.Tagline,
            Genres = d.Genres?.Select(g => g.Name).OfType<string>().ToList() ?? new(),
            Runtime = d.Runtime ?? d.EpisodeRunTime?.FirstOrDefault(),
            Providers = d.Flatrate(cfg.Region).Where(p => serviceNames.ContainsKey(p.Id)).Select(p => serviceNames[p.Id]).Distinct().ToList(),
            Seasons = seasons
                .Select(s => new JellyboostDiscoverSeasonInfo
                {
                    SeasonNumber = s.SeasonNumber,
                    Name = s.Name,
                    EpisodeCount = s.EpisodeCount,
                    Status = seasonStatus.GetValueOrDefault(s.SeasonNumber, ItemStatus.Missing),
                })
                .ToList(),
        };
    }

    /// <summary>
    /// Per season: what Jellyfin has (all of TMDB's episodes = available, some = partial), else what
    /// jellyboost-grab has or is fetching.
    /// </summary>
    internal static Dictionary<int, string> SeasonStatuses(IEnumerable<TmdbSeason> seasons, GrabMedia? media, IReadOnlyDictionary<int, int> inJellyfin)
    {
        var result = new Dictionary<int, string>();
        foreach (var s in seasons)
        {
            var have = inJellyfin.GetValueOrDefault(s.SeasonNumber);
            var known = media?.Seasons.FirstOrDefault(x => x.Season == s.SeasonNumber);
            var fromGrab = known is null ? ItemStatus.Missing : StatusOverlay.SeasonStatus(known);
            result[s.SeasonNumber] = have > 0 && have >= s.EpisodeCount ? ItemStatus.Available
                : fromGrab != ItemStatus.Missing ? fromGrab
                : have > 0 ? ItemStatus.Partial
                : ItemStatus.Missing;
        }

        return result;
    }

    /// <summary>
    /// Titles jellyboost-grab is downloading right now (most advanced first), wanted titles not
    /// downloading yet, and the status of every known title. Cheap enough to poll: jellyboost-grab is
    /// read every 30 s at most, the library every 5 min, titles every 24 h (per language). Titles are in the user's language
    /// (null: the household language).
    /// </summary>
    public async Task<JellyboostDiscoverLiveInfo> GetLiveAsync(string? jellyfinUserId, CancellationToken ct)
    {
        var grab = await _grab.GetAsync(ct).ConfigureAwait(false);
        var library = _library.Get();
        var locale = LocaleFor(jellyfinUserId);
        var live = new JellyboostDiscoverLiveInfo { Statuses = StatusOverlay.All(grab, library) };

        var active = grab.Values.Where(m => m.Queue.Count > 0).Select(m => (Type: m.MediaType, m.TmdbId)).ToList();
        var items = await HydrateAsync(active, locale, ct).ConfigureAwait(false);
        live.Downloads = StatusOverlay.Apply(items.OfType<JellyboostDiscoverItem>(), grab, library)
            .Where(i => i.Download is not null)
            .OrderBy(i => i.Download!.Status == "downloading" ? 0 : 1)
            .ThenByDescending(i => i.Download!.Progress)
            .ToList();

        live.Downloads = await _posters.ApplyAsync(live.Downloads, jellyfinUserId, ct).ConfigureAwait(false);
        live.Requests = await _posters.ApplyAsync(await WantedAsync(grab, library, locale, ct).ConfigureAwait(false), jellyfinUserId, ct).ConfigureAwait(false);
        return live;
    }

    /// <summary>Wanted titles (not there, not downloading) with where they stand; newest request first.</summary>
    private async Task<List<JellyboostDiscoverItem>> WantedAsync(Dictionary<string, GrabMedia> grab, IReadOnlyDictionary<string, string> library, string locale, CancellationToken ct)
    {
        var records = _store.LoadRequests();
        var now = DateTime.UtcNow;
        var wanted = grab
            .Where(p => StatusOverlay.StatusOf(p.Key, grab, library) != ItemStatus.Available)
            .Select(p => (p.Value, Request: RequestSummary.From(p.Value, records.GetValueOrDefault(p.Key), now)))
            .Where(p => p.Request is not null)
            .ToList();
        var items = await HydrateAsync(wanted.Select(w => (w.Value.MediaType, w.Value.TmdbId)).ToList(), locale, ct).ConfigureAwait(false);
        var result = new List<JellyboostDiscoverItem>();
        for (var i = 0; i < wanted.Count; i++)
        {
            if (items[i] is { } item)
            {
                var overlaid = StatusOverlay.Apply(new[] { item }, grab, library)[0];
                overlaid.Request = wanted[i].Request;
                result.Add(overlaid);
            }
        }

        return result.OrderByDescending(i => i.Request!.RequestedAt).ToList();
    }

    /// <summary>
    /// Adds a title to jellyboost-grab (only the given seasons of a series; null = all) and has it searched; throws
    /// <see cref="ServiceException"/> with a user-facing message.
    /// </summary>
    public async Task RequestAsync(string mediaType, int tmdbId, IReadOnlyList<int>? seasons, string jellyfinUserId, string? userName, CancellationToken ct)
    {
        if (!CanRequest(jellyfinUserId))
        {
            throw new ServiceException(HttpStatusCode.Forbidden, "You are not allowed to request titles: ask an administrator.");
        }

        if (mediaType == "movie")
        {
            await _grab.RequestMovieAsync(tmdbId, userName, ct).ConfigureAwait(false);
        }
        else
        {
            await _grab.RequestSeriesAsync(tmdbId, seasons, userName, ct).ConfigureAwait(false);
        }

        UpdateRecords(records => records[GrabLibrary.Key(mediaType, tmdbId)] = new RequestRecord
        {
            UserId = jellyfinUserId,
            UserName = userName,
            At = DateTime.UtcNow,
            Seasons = seasons?.ToList() ?? new(),
        });
    }

    /// <summary>
    /// Notes that a user asked for seasons of a series outside Discover (the missing seasons of a series page), so Discover shows
    /// who asked; the seasons are added to those of an earlier request.
    /// </summary>
    public void RecordSeasonRequest(int tmdbId, IReadOnlyList<int> seasons, string jellyfinUserId, string? userName)
        => UpdateRecords(records =>
        {
            var key = GrabLibrary.Key("tv", tmdbId);
            var earlier = records.GetValueOrDefault(key);
            records[key] = new RequestRecord
            {
                UserId = jellyfinUserId,
                UserName = userName,
                At = DateTime.UtcNow,
                // an earlier request without seasons asked for the whole series, which still holds
                Seasons = earlier is { Seasons.Count: 0 } ? new() : (earlier?.Seasons ?? new()).Concat(seasons).Distinct().Order().ToList(),
            };
        });

    /// <summary>
    /// Searches again for a wanted title jellyboost-grab did not find (series: the given seasons, null
    /// or empty = every wanted one); keeps who requested it and shows it as searching again.
    /// </summary>
    public async Task SearchAgainAsync(string mediaType, int tmdbId, IReadOnlyList<int>? seasons, string jellyfinUserId, CancellationToken ct)
    {
        if (!CanRequest(jellyfinUserId))
        {
            throw new ServiceException(HttpStatusCode.Forbidden, "You are not allowed to request titles: ask an administrator.");
        }

        var key = GrabLibrary.Key(mediaType, tmdbId);
        var grab = await _grab.GetAsync(ct).ConfigureAwait(false);
        if (!grab.TryGetValue(key, out var media) || RequestSummary.From(media, null, DateTime.UtcNow) is null)
        {
            throw new ServiceException(HttpStatusCode.Conflict, "This title is not waiting for a download.");
        }

        if (mediaType == "tv" && seasons is { Count: > 0 })
        {
            var wanted = media.WantedSeasons.Select(s => s.Season).ToHashSet();
            var other = seasons.Where(n => !wanted.Contains(n)).ToList();
            if (other.Count > 0)
            {
                throw new ServiceException(HttpStatusCode.Conflict,
                    $"Season {string.Join(", ", other)} is not waiting for a download.");
            }
        }

        await _grab.SearchAsync(media, mediaType == "tv" ? seasons : null, ct).ConfigureAwait(false);
        UpdateRecords(records =>
        {
            var r = records.GetValueOrDefault(key) ?? new RequestRecord { At = media.Added ?? DateTime.UtcNow };
            r.SearchedAt = DateTime.UtcNow;
            records[key] = r;
        });
    }

    private void UpdateRecords(Action<Dictionary<string, RequestRecord>> change)
    {
        lock (_requestsLock)
        {
            var records = _store.LoadRequests();
            change(records);
            // forget requests nobody looks at any more
            var now = DateTime.UtcNow;
            foreach (var old in records.Where(r => now - new[] { r.Value.At, r.Value.SearchedAt ?? r.Value.At }.Max() > TimeSpan.FromDays(365)).Select(r => r.Key).ToList())
            {
                records.Remove(old);
            }

            _store.SaveRequests(records);
        }
    }
}
