using System.Globalization;
using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Jellyboost.Discover.Clients;
using Jellyboost.Discover.Grab;
using Jellyboost.Grab;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyboost.Discover.Feeds;

/// <summary>The state of a season or an episode on the series page, next to what Jellyfin has.</summary>
public static class MissingState
{
    public const string Available = "available";
    /// <summary>A season with some episodes there and some missing.</summary>
    public const string Partial = "partial";
    /// <summary>Aired, not there and not asked for.</summary>
    public const string Missing = "missing";
    /// <summary>Not aired yet (or no air date).</summary>
    public const string Upcoming = "upcoming";
    /// <summary>Asked for, not downloading yet.</summary>
    public const string Requested = "requested";
    public const string Downloading = "downloading";
}

/// <summary>What the series page shows of a series: every season, and the episodes of a season page.</summary>
public class JellyboostMissingResponse
{
    /// <summary>Whether the user may request what is missing.</summary>
    [JsonPropertyName("canRequest")] public bool CanRequest { get; set; }
    /// <summary>Whether episodes are listed (jellyboost-grab knows the series); else only seasons can be asked for.</summary>
    [JsonPropertyName("episodesKnown")] public bool EpisodesKnown { get; set; }
    [JsonPropertyName("seasons")] public List<JellyboostMissingSeason> Seasons { get; set; } = new();
}

public class JellyboostMissingSeason
{
    [JsonPropertyName("seasonNumber")] public int SeasonNumber { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    /// <summary>Episodes the season has (aired or not).</summary>
    [JsonPropertyName("episodeCount")] public int EpisodeCount { get; set; }
    /// <summary>Aired episodes that can be requested.</summary>
    [JsonPropertyName("missingCount")] public int MissingCount { get; set; }
    [JsonPropertyName("state")] public string State { get; set; } = MissingState.Missing;
    /// <summary>Fraction done (0 to 1) of what is downloading for the season.</summary>
    [JsonPropertyName("progress")] public double? Progress { get; set; }
    /// <summary>Only on a season page, and only when <see cref="JellyboostMissingResponse.EpisodesKnown"/>.</summary>
    [JsonPropertyName("episodes")] public List<JellyboostMissingEpisode>? Episodes { get; set; }
}

public class JellyboostMissingEpisode
{
    [JsonPropertyName("season")] public int Season { get; set; }
    [JsonPropertyName("episode")] public int Episode { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    /// <summary>ISO date; null when TMDB has none.</summary>
    [JsonPropertyName("airDate")] public string? AirDate { get; set; }
    [JsonPropertyName("state")] public string State { get; set; } = MissingState.Missing;
    [JsonPropertyName("progress")] public double? Progress { get; set; }
}

public class JellyboostMissingEpisodeRef
{
    [JsonPropertyName("season")] public int Season { get; set; }
    [JsonPropertyName("episode")] public int Episode { get; set; }
}

/// <summary>Body of <c>POST Missing/{itemId}/Request</c>: whole seasons, single episodes, or both.</summary>
public class JellyboostMissingRequestBody
{
    [JsonPropertyName("seasons")] public List<int>? Seasons { get; set; }
    [JsonPropertyName("episodes")] public List<JellyboostMissingEpisodeRef>? Episodes { get; set; }
}

/// <summary>
/// The seasons and episodes of a library series that Jellyfin does not have, and asking jellyboost-grab for them. The episodes come
/// from jellyboost-grab, which keeps TMDB's list of every series of the library. Asking marks only those episodes wanted: it never
/// turns on "follow new episodes".
/// </summary>
public partial class MissingService
{
    private readonly IGrabClient _grabClient;
    private readonly GrabLibrary _grab;
    private readonly FeedService _feeds;
    private readonly ILibraryManager _libraryManager;

    public MissingService(IGrabClient grabClient, GrabLibrary grab, FeedService feeds, ILibraryManager libraryManager)
    {
        _grabClient = grabClient;
        _grab = grab;
        _feeds = feeds;
        _libraryManager = libraryManager;
    }

    /// <summary>
    /// A series: every season (no episodes). A season: that season with its episodes. Null when the item is neither, or has no
    /// TMDB id.
    /// </summary>
    public async Task<JellyboostMissingResponse?> GetAsync(Guid itemId, string jellyfinUserId, CancellationToken ct)
    {
        if (Resolve(itemId) is not { } target)
        {
            return null;
        }

        var have = Have(target.Series);
        var title = await ReadTitleAsync(target.TmdbId, ct).ConfigureAwait(false);
        var response = new JellyboostMissingResponse { CanRequest = _feeds.CanRequest(jellyfinUserId) };
        if (title is not null)
        {
            response.EpisodesKnown = true;
            response.Seasons = Build(title, have, Today);
        }
        else
        {
            // jellyboost-grab does not know the series yet: TMDB's seasons, as Discover shows them
            var details = await _feeds.GetDetailsAsync("tv", target.TmdbId, jellyfinUserId, ct).ConfigureAwait(false);
            response.Seasons = details?.Seasons.Select(s => FromDiscover(s, have)).ToList() ?? new();
        }

        if (target.SeasonNumber is { } season)
        {
            response.Seasons = response.Seasons.Where(s => s.SeasonNumber == season).ToList();
        }
        else
        {
            response.Seasons.ForEach(s => s.Episodes = null);
        }

        return response;
    }

    /// <summary>Asks jellyboost-grab for missing seasons and episodes; throws <see cref="ServiceException"/> with a user-facing message.</summary>
    public async Task RequestAsync(Guid itemId, JellyboostMissingRequestBody body, string jellyfinUserId, string? userName, CancellationToken ct)
    {
        if (!_feeds.CanRequest(jellyfinUserId))
        {
            throw new ServiceException(HttpStatusCode.Forbidden, "You are not allowed to request titles: ask an administrator.");
        }

        if (Resolve(itemId) is not { } target)
        {
            throw new ServiceException(HttpStatusCode.NotFound, "This series is not in the library or has no TMDB id.");
        }

        var seasons = body.Seasons?.Where(s => s > 0).Distinct().Order().ToList() ?? new();
        var episodes = body.Episodes?.Where(e => e.Season > 0 && e.Episode > 0).Select(e => (e.Season, e.Episode)).Distinct().ToList() ?? new();
        if (seasons.Count == 0 && episodes.Count == 0)
        {
            throw new ServiceException(HttpStatusCode.BadRequest, "Nothing to request.");
        }

        var title = await ReadTitleAsync(target.TmdbId, ct).ConfigureAwait(false);
        if (title is null)
        {
            if (episodes.Count > 0)
            {
                throw new ServiceException(HttpStatusCode.Conflict, "The episodes of this series are not known yet: request the whole season.");
            }

            await GrabLibrary.Wrap(() => _grabClient.RequestTitleAsync("series", target.TmdbId, seasons, userName, false, ct)).ConfigureAwait(false);
        }
        else
        {
            var ids = EpisodeIdsToWant(title, Have(target.Series), Today, seasons, episodes);
            await GrabLibrary.Wrap(() => _grabClient.PatchTitleAsync(
                title.Id,
                new GrabPatch { Episodes = ids.ToDictionary(id => id.ToString(CultureInfo.InvariantCulture), _ => true) },
                ct)).ConfigureAwait(false);
        }

        if (seasons.Count > 0)
        {
            _feeds.RecordSeasonRequest(target.TmdbId, seasons, jellyfinUserId, userName);
        }

        _grab.Invalidate();
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    /// <summary>
    /// The grab episode ids to mark wanted: a season brings its missing and upcoming episodes, an episode itself. Throws a 409 when
    /// something asked is already there, asked for, not aired, or unknown.
    /// </summary>
    internal static List<int> EpisodeIdsToWant(GrabTitle title, ISet<(int Season, int Episode)> have, DateOnly today, IReadOnlyList<int> seasons, IReadOnlyList<(int Season, int Episode)> episodes)
    {
        var active = ActiveDownloads(title);
        var ids = new List<int>();
        foreach (var season in seasons)
        {
            var open = title.Episodes.Items
                .Where(e => e.Season == season)
                .Where(e => StateOf(e, have, active, today).State is MissingState.Missing or MissingState.Upcoming && !e.Wanted)
                .ToList();
            if (!open.Any(e => StateOf(e, have, active, today).State == MissingState.Missing))
            {
                throw new ServiceException(HttpStatusCode.Conflict, $"Season {season} has nothing missing to request.");
            }

            ids.AddRange(open.Select(e => e.Id));
        }

        foreach (var (s, n) in episodes)
        {
            var episode = title.Episodes.Items.FirstOrDefault(e => e.Season == s && e.Episode == n)
                ?? throw new ServiceException(HttpStatusCode.Conflict, $"S{s:00}E{n:00} is not an episode of this series.");
            var state = StateOf(episode, have, active, today).State;
            if (state != MissingState.Missing)
            {
                throw new ServiceException(HttpStatusCode.Conflict, state switch
                {
                    MissingState.Upcoming => $"S{s:00}E{n:00} has not aired yet.",
                    MissingState.Available => $"S{s:00}E{n:00} is already available.",
                    _ => $"S{s:00}E{n:00} is already requested.",
                });
            }

            ids.Add(episode.Id);
        }

        return ids.Distinct().ToList();
    }

    /// <summary>Every season of a series jellyboost-grab knows (specials left out), with its episodes.</summary>
    internal static List<JellyboostMissingSeason> Build(GrabTitle title, ISet<(int Season, int Episode)> have, DateOnly today)
    {
        var active = ActiveDownloads(title);
        return title.Episodes.Items
            .Where(e => e.Season > 0)
            .GroupBy(e => e.Season)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var episodes = g.OrderBy(e => e.Episode).Select(e =>
                {
                    var (state, progress) = StateOf(e, have, active, today);
                    return new JellyboostMissingEpisode
                    {
                        Season = e.Season, Episode = e.Episode, Name = e.Name, AirDate = e.AirDate, State = state, Progress = progress,
                    };
                }).ToList();
                var downloading = episodes.Where(e => e.State == MissingState.Downloading).ToList();
                return new JellyboostMissingSeason
                {
                    SeasonNumber = g.Key,
                    EpisodeCount = episodes.Count,
                    MissingCount = episodes.Count(e => e.State == MissingState.Missing),
                    State = SeasonState(episodes.Select(e => e.State).ToList()),
                    Progress = downloading.Count > 0 ? downloading.Average(e => e.Progress ?? 0) : null,
                    Episodes = episodes,
                };
            })
            .ToList();
    }

    /// <summary>Downloading wins (something is coming), then what can still be asked, then what was asked, then what is there.</summary>
    internal static string SeasonState(IReadOnlyList<string> episodes)
    {
        var available = episodes.Count(e => e == MissingState.Available);
        if (episodes.Contains(MissingState.Downloading))
        {
            return MissingState.Downloading;
        }

        if (episodes.Contains(MissingState.Missing))
        {
            return available > 0 || episodes.Contains(MissingState.Requested) ? MissingState.Partial : MissingState.Missing;
        }

        if (episodes.Contains(MissingState.Requested))
        {
            return MissingState.Requested;
        }

        return available > 0 ? MissingState.Available : MissingState.Upcoming;
    }

    /// <summary>Jellyfin's copy or grab's file: there. Else what grab is fetching, was asked, or whether it has aired.</summary>
    internal static (string State, double? Progress) StateOf(GrabEpisode e, ISet<(int Season, int Episode)> have, IReadOnlyDictionary<int, double> active, DateOnly today)
    {
        if (have.Contains((e.Season, e.Episode)) || e.File is not null)
        {
            return (MissingState.Available, null);
        }

        if (active.TryGetValue(e.Id, out var fraction))
        {
            return (MissingState.Downloading, fraction);
        }

        var aired = DateOnly.TryParse(e.AirDate, CultureInfo.InvariantCulture, out var date) && date <= today;
        if (!aired)
        {
            return (MissingState.Upcoming, null);
        }

        return (e.Wanted ? MissingState.Requested : MissingState.Missing, null);
    }

    /// <summary>Episode id -> fraction done, of the downloads still going.</summary>
    private static Dictionary<int, double> ActiveDownloads(GrabTitle title)
    {
        var result = new Dictionary<int, double>();
        foreach (var d in title.Downloads.Where(d => d.IsActive))
        {
            foreach (var id in d.EpisodeIds)
            {
                result[id] = Math.Max(result.GetValueOrDefault(id), d.Fraction);
            }
        }

        return result;
    }

    /// <summary>A season as Discover shows it, when grab has no episodes.</summary>
    internal static JellyboostMissingSeason FromDiscover(JellyboostDiscoverSeasonInfo s, ISet<(int Season, int Episode)> have)
    {
        var there = have.Count(h => h.Season == s.SeasonNumber);
        return new JellyboostMissingSeason
        {
            SeasonNumber = s.SeasonNumber,
            Name = s.Name,
            EpisodeCount = s.EpisodeCount,
            MissingCount = s.Status is ItemStatus.Missing or ItemStatus.Partial ? Math.Max(0, s.EpisodeCount - there) : 0,
            State = s.Status switch
            {
                ItemStatus.Available => MissingState.Available,
                ItemStatus.Partial => MissingState.Partial,
                ItemStatus.Requested => MissingState.Requested,
                _ => MissingState.Missing,
            },
        };
    }

    private async Task<GrabTitle?> ReadTitleAsync(int tmdbId, CancellationToken ct)
    {
        try
        {
            var summary = (await _grabClient.GetTitlesAsync("series", tmdbId, null, ct).ConfigureAwait(false)).FirstOrDefault(t => t.TmdbId == tmdbId);
            return summary is null ? null : await _grabClient.GetTitleAsync(summary.Id, ct).ConfigureAwait(false);
        }
        catch (GrabException e)
        {
            throw GrabLibrary.ServiceExceptionOf(e);
        }
    }

    /// <summary>The series of a Series or Season item, its TMDB id, and the season number of a Season.</summary>
    private (Series Series, int TmdbId, int? SeasonNumber)? Resolve(Guid itemId)
    {
        var item = _libraryManager.GetItemById(itemId);
        var (series, season) = item switch
        {
            Series s => (s, (int?)null),
            Season s => (s.Series, s.IndexNumber),
            _ => (null, null),
        };
        if (series is null || (item is Season && season is not > 0))
        {
            return null;
        }

        return int.TryParse(series.GetProviderId(MetadataProvider.Tmdb), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tmdb) && tmdb > 0
            ? (series, tmdb, season)
            : null;
    }

    /// <summary>(season, episode) of every episode Jellyfin has, a double episode counting for each of its numbers.</summary>
    private HashSet<(int Season, int Episode)> Have(Series series)
    {
        var have = new HashSet<(int Season, int Episode)>();
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Episode },
            AncestorIds = new[] { series.Id },
            Recursive = true,
            IsVirtualItem = false,
        });
        foreach (var e in items.OfType<Episode>())
        {
            // a file not refreshed yet has no numbers: its season folder, then the SxxEyy of its name
            var named = NumbersOf(e.Path);
            var season = e.ParentIndexNumber ?? e.Season?.IndexNumber ?? named?.Season;
            var first = e.IndexNumber ?? named?.First;
            if (season is not > 0 || first is not { } from)
            {
                continue;
            }

            var to = e.IndexNumber is not null ? e.IndexNumberEnd ?? from : named?.Last ?? from;
            for (var n = from; n <= Math.Max(from, to); n++)
            {
                have.Add((season.Value, n));
            }
        }

        return have;
    }

    /// <summary>Season and episode numbers of a file name such as <c>Show.S02E03.mkv</c> or <c>Show.S02E03-E04.mkv</c>.</summary>
    internal static (int Season, int First, int Last)? NumbersOf(string? path)
    {
        var match = EpisodeName().Match(Path.GetFileName(path ?? string.Empty));
        if (!match.Success)
        {
            return null;
        }

        var season = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var first = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var last = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : first;
        return (season, first, last);
    }

    [GeneratedRegex(@"[Ss](\d{1,3})[Ee](\d{1,4})(?:-?[Ee](\d{1,4}))?")]
    private static partial Regex EpisodeName();
}
