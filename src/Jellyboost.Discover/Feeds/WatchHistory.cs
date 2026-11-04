using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyboost.Discover.Feeds;

/// <summary>A title the user watched, which recommendations start from.</summary>
public class Seed
{
    public string MediaType { get; set; } = "movie";
    public int TmdbId { get; set; }
    public string Title { get; set; } = string.Empty;
    /// <summary>How much it counts: recent and favourite titles more.</summary>
    public double Weight { get; set; } = 1;
    /// <summary>A favourite of the user: recommendations from it say "because you liked".</summary>
    public bool Favorite { get; set; }

    public string Key => MediaType + ":" + TmdbId;
}

/// <summary>What a user watched, as far as recommendations are concerned.</summary>
public class History
{
    /// <summary>
    /// Most recently watched first (at most <see cref="WatchHistory.SeedsPerType"/> per type), then
    /// favourites not among them (at most <see cref="WatchHistory.FavoriteSeedsPerType"/> per type).
    /// </summary>
    public List<Seed> Seeds { get; set; } = new();
    /// <summary>Keys ("movie:123") of every movie watched and every series started: never recommended.</summary>
    public HashSet<string> Watched { get; set; } = new();
    /// <summary>Changes when the user watches something, so cached recommendations can be told apart.</summary>
    public string Signature { get; set; } = string.Empty;
}

/// <summary>A Jellyfin user's watch history: played movies, and series with played episodes.</summary>
public class WatchHistory
{
    public const int SeedsPerType = 12;
    public const int FavoriteSeedsPerType = 12;
    /// <summary>A favourite counts like a favourite watched today, however long ago it was played.</summary>
    public const double FavoriteWeight = 1.5;
    private const int RecentEpisodes = 500;
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);
    /// <summary>A title watched this long ago counts half as much as one watched today.</summary>
    private const double HalfLifeDays = 60;

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userData;
    private readonly ConcurrentDictionary<Guid, (DateTime At, History History)> _cache = new();

    public WatchHistory(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userData)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userData = userData;
    }

    internal static double Weight(DateTime? lastPlayed, bool favorite, DateTime now)
    {
        var days = lastPlayed is { } d ? Math.Max(0, (now - d).TotalDays) : 365;
        return Math.Pow(0.5, days / HalfLifeDays) * (favorite ? 1.5 : 1);
    }

    public History Get(string jellyfinUserId)
    {
        if (!Guid.TryParse(jellyfinUserId, out var id) || _userManager.GetUserById(id) is not { } user)
        {
            return new History();
        }

        if (_cache.TryGetValue(id, out var hit) && DateTime.UtcNow - hit.At < Ttl)
        {
            return hit.History;
        }

        var now = DateTime.UtcNow;
        var history = new History();
        var latest = DateTime.MinValue;

        // movies, most recently played first
        var movies = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie },
            IsPlayed = true,
            Recursive = true,
            OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
        });
        var movieSeeds = 0;
        foreach (var m in movies)
        {
            if (!TryTmdb(m, out var tmdb))
            {
                continue;
            }

            history.Watched.Add("movie:" + tmdb);
            if (movieSeeds < SeedsPerType)
            {
                var data = _userData.GetUserData(user, m);
                latest = Max(latest, data?.LastPlayedDate);
                history.Seeds.Add(new Seed { MediaType = "movie", TmdbId = tmdb, Title = m.Name, Weight = Weight(data?.LastPlayedDate, data?.IsFavorite == true, now), Favorite = data?.IsFavorite == true });
                movieSeeds++;
            }
        }

        // series: from the episodes played lately, plus the series fully watched
        var episodes = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { BaseItemKind.Episode },
            IsPlayed = true,
            Recursive = true,
            OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
            Limit = RecentEpisodes,
        });
        var seriesSeeds = 0;
        var seen = new HashSet<Guid>();
        foreach (var e in episodes.OfType<Episode>())
        {
            if (e.SeriesId.Equals(Guid.Empty) || !seen.Add(e.SeriesId) || _libraryManager.GetItemById(e.SeriesId) is not { } series || !TryTmdb(series, out var tmdb))
            {
                continue;
            }

            history.Watched.Add("tv:" + tmdb);
            if (seriesSeeds < SeedsPerType)
            {
                // when it was watched is the episode's; a favourite is the series'
                var played = _userData.GetUserData(user, e)?.LastPlayedDate;
                latest = Max(latest, played);
                var favorite = _userData.GetUserData(user, series)?.IsFavorite == true;
                history.Seeds.Add(new Seed { MediaType = "tv", TmdbId = tmdb, Title = series.Name, Weight = Weight(played, favorite, now), Favorite = favorite });
                seriesSeeds++;
            }
        }

        foreach (var s in _libraryManager.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = new[] { BaseItemKind.Series }, IsPlayed = true, Recursive = true }))
        {
            if (TryTmdb(s, out var tmdb))
            {
                history.Watched.Add("tv:" + tmdb);
            }
        }

        // favourites: explicit taste, a seed even when not played lately (or ever)
        var favourites = new List<Seed>();
        foreach (var f in _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series },
            IsFavorite = true,
            Recursive = true,
        }))
        {
            if (TryTmdb(f, out var tmdb))
            {
                favourites.Add(new Seed { MediaType = f is Series ? "tv" : "movie", TmdbId = tmdb, Title = f.Name, Weight = FavoriteWeight, Favorite = true });
            }
        }

        history.Seeds = MergeFavorites(history.Seeds, favourites, FavoriteSeedsPerType);
        var favouriteKeys = string.Join(",", favourites.Select(f => f.Key).Order(StringComparer.Ordinal));
        history.Signature = $"{movies.Count}-{episodes.Count}-{latest.Ticks}-{favourites.Count}-{StableHash(favouriteKeys)}";
        _cache[id] = (now, history);
        return history;
    }

    /// <summary>
    /// Adds favourites to the history seeds: one already seeded keeps the larger weight, the others
    /// are appended, at most <paramref name="perType"/> per type. A title seeded twice (two library
    /// items share its TMDB id, e.g. two copies of a movie) is kept once, with the larger weight.
    /// </summary>
    internal static List<Seed> MergeFavorites(List<Seed> history, IEnumerable<Seed> favourites, int perType)
    {
        var merged = new List<Seed>();
        var byKey = new Dictionary<string, Seed>();
        foreach (var h in history)
        {
            if (byKey.TryGetValue(h.Key, out var first))
            {
                first.Weight = Math.Max(first.Weight, h.Weight);
                first.Favorite |= h.Favorite;
                continue;
            }

            merged.Add(h);
            byKey[h.Key] = h;
        }

        var added = new Dictionary<string, int>();
        foreach (var f in favourites)
        {
            if (byKey.TryGetValue(f.Key, out var seeded))
            {
                seeded.Weight = Math.Max(seeded.Weight, f.Weight);
                seeded.Favorite |= f.Favorite;
                continue;
            }

            if (added.GetValueOrDefault(f.MediaType) >= perType)
            {
                continue;
            }

            merged.Add(f);
            byKey[f.Key] = f;
            added[f.MediaType] = added.GetValueOrDefault(f.MediaType) + 1;
        }

        return merged;
    }

    /// <summary>FNV-1a: string.GetHashCode is randomised per process.</summary>
    private static uint StableHash(string s)
    {
        var h = 2166136261u;
        foreach (var c in s)
        {
            h = (h ^ c) * 16777619u;
        }

        return h;
    }

    /// <summary>The library item, if this user may see it (library access, parental rating).</summary>
    public bool CanSee(string jellyfinUserId, string jellyfinItemId)
    {
        return Guid.TryParse(jellyfinUserId, out var uid) && Guid.TryParse(jellyfinItemId, out var iid)
            && _userManager.GetUserById(uid) is { } user
            && _libraryManager.GetItemById(iid) is { } item
            && item.IsVisibleStandalone(user);
    }

    /// <summary>The tag of Archiverr's placeholders (archived movies and fully archived series), from their NFO.</summary>
    public const string ArchivedTag = "Archived";

    /// <summary>An Archiverr placeholder: in Jellyfin's lists, but not playable until restored.</summary>
    public bool IsArchived(string jellyfinItemId)
        => Guid.TryParse(jellyfinItemId, out var iid)
            && _libraryManager.GetItemById(iid) is { } item
            && item.Tags.Contains(ArchivedTag, StringComparer.OrdinalIgnoreCase);

    private static bool TryTmdb(BaseItem item, out int tmdb)
        => int.TryParse(item.GetProviderId(MetadataProvider.Tmdb), out tmdb) && tmdb > 0;

    private static DateTime Max(DateTime a, DateTime? b) => b is { } v && v > a ? v : a;
}
