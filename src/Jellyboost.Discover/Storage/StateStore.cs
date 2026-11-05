using System.Text.Json;
using Jellyboost.Data;
using Jellyboost.Data.Entities.Discover;
using Jellyboost.Discover.Feeds;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Storage;

/// <summary>
/// Discover's persistent state (title map, Top 10, requests, catalogue snapshots, "for you" lists), kept in
/// <c>jellyboost.db</c>. Every <c>Save*</c> replaces the whole state it is given, like the JSON files it replaces did.
/// </summary>
public class StateStore
{
    private readonly JellyboostDatabase _database;
    private readonly ILogger<StateStore> _logger;
    private readonly object _lock = new();

    public StateStore(JellyboostDatabase database, ILogger<StateStore> logger)
    {
        _database = database;
        _logger = logger;
    }

    /// <summary>Makes <paramref name="existing"/> match <paramref name="desired"/>: updates, inserts and deletes.</summary>
    private static void Replace<T, TKey>(JellyboostDbContext db, IEnumerable<T> desired, Func<T, TKey> key, Action<T, T> copy)
        where T : class
        where TKey : notnull
    {
        var set = db.Set<T>();
        var existing = set.ToDictionary(key);
        var seen = new HashSet<TKey>();
        foreach (var item in desired)
        {
            var k = key(item);
            seen.Add(k);
            if (existing.TryGetValue(k, out var current))
            {
                copy(item, current);
            }
            else
            {
                set.Add(item);
            }
        }

        set.RemoveRange(existing.Where(e => !seen.Contains(e.Key)).Select(e => e.Value));
    }

    /// <summary>Netflix title -> TMDB id. Keys are "movie|normalized title".</summary>
    public Dictionary<string, int> LoadTitleMap()
    {
        lock (_lock)
        {
            using var db = _database.CreateContext();
            return db.DiscoverTitleMap.AsNoTracking().ToDictionary(e => e.Key, e => e.TmdbId);
        }
    }

    public void SaveTitleMap(Dictionary<string, int> map)
    {
        lock (_lock)
        {
            using var db = _database.CreateContext();
            Replace(
                db,
                map.Select(kv => new DiscoverTitleMapEntry { Key = kv.Key, TmdbId = kv.Value }),
                e => e.Key,
                (from, to) => to.TmdbId = from.TmdbId);
            db.SaveChanges();
        }
    }

    public Top10Snapshot LoadTop10()
    {
        lock (_lock)
        {
            using var db = _database.CreateContext();
            var snapshot = new Top10Snapshot();
            if (db.DiscoverTop10.AsNoTracking().FirstOrDefault() is { } header)
            {
                snapshot.Region = header.Region;
                snapshot.Week = header.Week;
                snapshot.FetchedAt = header.FetchedAt;
            }

            snapshot.Entries = db.DiscoverTop10Entries.AsNoTracking()
                .OrderBy(e => e.Position)
                .Select(e => new Top10Entry { MediaType = e.MediaType, Rank = e.Rank, ShowTitle = e.ShowTitle, SeasonTitle = e.SeasonTitle, TmdbId = e.TmdbId })
                .ToList();
            return snapshot;
        }
    }

    public void SaveTop10(Top10Snapshot snapshot)
    {
        lock (_lock)
        {
            using var db = _database.CreateContext();
            Replace(
                db,
                new[] { new DiscoverTop10 { Id = 1, Region = snapshot.Region, Week = snapshot.Week, FetchedAt = snapshot.FetchedAt } },
                e => e.Id,
                (from, to) =>
                {
                    to.Region = from.Region;
                    to.Week = from.Week;
                    to.FetchedAt = from.FetchedAt;
                });
            Replace(
                db,
                snapshot.Entries.Select((e, i) => new DiscoverTop10Entry
                {
                    Position = i,
                    MediaType = e.MediaType,
                    Rank = e.Rank,
                    ShowTitle = e.ShowTitle,
                    SeasonTitle = e.SeasonTitle,
                    TmdbId = e.TmdbId,
                }),
                e => e.Position,
                (from, to) =>
                {
                    to.MediaType = from.MediaType;
                    to.Rank = from.Rank;
                    to.ShowTitle = from.ShowTitle;
                    to.SeasonTitle = from.SeasonTitle;
                    to.TmdbId = from.TmdbId;
                });
            db.SaveChanges();
        }
    }

    /// <summary>Who requested what through Discover ("movie:123" -> request), since jellyboost-grab keeps only a name.</summary>
    public Dictionary<string, RequestRecord> LoadRequests()
    {
        lock (_lock)
        {
            using var db = _database.CreateContext();
            return db.DiscoverRequests.AsNoTracking().AsEnumerable().ToDictionary(
                e => e.Key,
                e => new RequestRecord
                {
                    UserId = e.UserId,
                    UserName = e.UserName,
                    At = e.At,
                    Seasons = ParseSeasons(e.Seasons),
                    SearchedAt = e.SearchedAt,
                });
        }
    }

    public void SaveRequests(Dictionary<string, RequestRecord> requests)
    {
        lock (_lock)
        {
            using var db = _database.CreateContext();
            Replace(
                db,
                requests.Select(kv => new DiscoverRequest
                {
                    Key = kv.Key,
                    UserId = kv.Value.UserId,
                    UserName = kv.Value.UserName,
                    At = kv.Value.At,
                    Seasons = JsonSerializer.Serialize(kv.Value.Seasons),
                    SearchedAt = kv.Value.SearchedAt,
                }),
                e => e.Key,
                (from, to) =>
                {
                    to.UserId = from.UserId;
                    to.UserName = from.UserName;
                    to.At = from.At;
                    to.Seasons = from.Seasons;
                    to.SearchedAt = from.SearchedAt;
                });
            db.SaveChanges();
        }
    }

    public CatalogState LoadCatalog()
    {
        lock (_lock)
        {
            using var db = _database.CreateContext();
            var state = new CatalogState
            {
                LastRun = db.DiscoverCatalogState.AsNoTracking().Select(s => s.LastRun).FirstOrDefault(),
                Baselines = db.DiscoverCatalogBaselines.AsNoTracking().ToDictionary(b => b.Key, b => b.Date),
            };
            foreach (var group in db.DiscoverCatalogSeen.AsNoTracking().AsEnumerable().GroupBy(s => s.Key))
            {
                state.FirstSeen[group.Key] = group.ToDictionary(s => s.TmdbId, s => s.FirstSeen);
            }

            return state;
        }
    }

    public void SaveCatalog(CatalogState state)
    {
        lock (_lock)
        {
            using var db = _database.CreateContext();
            Replace(
                db,
                new[] { new DiscoverCatalogState { Id = 1, LastRun = state.LastRun } },
                e => e.Id,
                (from, to) => to.LastRun = from.LastRun);
            Replace(
                db,
                state.Baselines.Select(kv => new DiscoverCatalogBaseline { Key = kv.Key, Date = kv.Value }),
                e => e.Key,
                (from, to) => to.Date = from.Date);
            Replace(
                db,
                state.FirstSeen.SelectMany(c => c.Value.Select(t => new DiscoverCatalogSeen { Key = c.Key, TmdbId = t.Key, FirstSeen = t.Value })),
                e => (e.Key, e.TmdbId),
                (from, to) => to.FirstSeen = from.FirstSeen);
            db.SaveChanges();
        }
    }

    /// <summary>Each user's last "Recommended for you" lists, shown at once after a restart.</summary>
    public Dictionary<string, ForYouEntry> LoadForYou()
    {
        lock (_lock)
        {
            using var db = _database.CreateContext();
            var result = new Dictionary<string, ForYouEntry>();
            foreach (var e in db.DiscoverForYou.AsNoTracking().AsEnumerable())
            {
                try
                {
                    result[e.Key] = new ForYouEntry
                    {
                        At = e.At,
                        Signature = e.Signature,
                        Page = JsonSerializer.Deserialize<JellyboostDiscoverRowPage>(e.PageJson) ?? new JellyboostDiscoverRowPage(),
                    };
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning("Jellyboost Discover: the stored list {Key} is corrupt, dropping it ({Message})", e.Key, ex.Message);
                }
            }

            return result;
        }
    }

    public void SaveForYou(Dictionary<string, ForYouEntry> lists)
    {
        lock (_lock)
        {
            using var db = _database.CreateContext();
            Replace(
                db,
                lists.Select(kv => new DiscoverForYou
                {
                    Key = kv.Key,
                    At = kv.Value.At,
                    Signature = kv.Value.Signature,
                    PageJson = JsonSerializer.Serialize(kv.Value.Page),
                }),
                e => e.Key,
                (from, to) =>
                {
                    to.At = from.At;
                    to.Signature = from.Signature;
                    to.PageJson = from.PageJson;
                });
            db.SaveChanges();
        }
    }

    private static List<int> ParseSeasons(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<int>>(json) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }
}

public class RequestRecord
{
    public string UserId { get; set; } = string.Empty;
    public string? UserName { get; set; }
    public DateTime At { get; set; }
    public List<int> Seasons { get; set; } = new();
    /// <summary>Last "search again" from Discover, which re-arms the search window.</summary>
    public DateTime? SearchedAt { get; set; }
}

/// <summary>A user's "Recommended for you" list, and the watch history it was computed from.</summary>
public class ForYouEntry
{
    public DateTime At { get; set; }
    public string Signature { get; set; } = string.Empty;
    public JellyboostDiscoverRowPage Page { get; set; } = new();
}
