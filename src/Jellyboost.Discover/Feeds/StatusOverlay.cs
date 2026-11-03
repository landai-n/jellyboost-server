using Jellyboost.Discover.Arr;

namespace Jellyboost.Discover.Feeds;

/// <summary>Sets <see cref="DiscoverItem.Status"/> from Radarr/Sonarr and the local Jellyfin library.</summary>
public static class StatusOverlay
{
    /// <summary>
    /// A title as Radarr/Sonarr see it: available (movie file, or every season there), partial
    /// (some seasons), requested (monitored, nothing yet) or missing.
    /// </summary>
    public static string FromArr(ArrMedia m)
    {
        if (m.MediaType == "movie")
        {
            return m.HasFile ? ItemStatus.Available : m.Monitored ? ItemStatus.Requested : ItemStatus.Missing;
        }

        var withFiles = m.Seasons.Where(s => s.Files > 0).ToList();
        if (withFiles.Count == 0)
        {
            return m.Seasons.Any(s => s.Monitored) ? ItemStatus.Requested : ItemStatus.Missing;
        }

        // every season that has aired is complete: the whole series is there
        var aired = m.Seasons.Where(s => s.Total > 0 || s.Files > 0).ToList();
        return aired.All(s => s.Complete) ? ItemStatus.Available : ItemStatus.Partial;
    }

    /// <summary>One season, for the dialog.</summary>
    public static string SeasonStatus(ArrSeason s)
        => s.Complete ? ItemStatus.Available
            : s.Monitored ? ItemStatus.Requested
            : s.Files > 0 ? ItemStatus.Partial
            : ItemStatus.Missing;

    /// <summary>Status of one title ("movie:123"), the same way <see cref="Apply"/> computes it.</summary>
    public static string StatusOf(string key, IReadOnlyDictionary<string, ArrMedia> arr, IReadOnlyDictionary<string, string> library)
    {
        var status = arr.TryGetValue(key, out var m) ? FromArr(m) : ItemStatus.Missing;
        // in Jellyfin counts as there, unless Sonarr knows only some seasons are
        return library.ContainsKey(key) && status != ItemStatus.Partial ? ItemStatus.Available : status;
    }

    /// <summary>Every title that is not "missing", grouped by status (what the UI polls to keep badges live).</summary>
    public static Dictionary<string, List<string>> All(IReadOnlyDictionary<string, ArrMedia> arr, IReadOnlyDictionary<string, string> library)
    {
        var result = new Dictionary<string, List<string>>
        {
            [ItemStatus.Available] = new(),
            [ItemStatus.Partial] = new(),
            [ItemStatus.Requested] = new(),
        };
        foreach (var key in arr.Keys.Concat(library.Keys).Distinct())
        {
            var status = StatusOf(key, arr, library);
            if (status != ItemStatus.Missing)
            {
                result[status].Add(key);
            }
        }

        return result;
    }

    public static List<JellyboostDiscoverItem> Apply(
        IEnumerable<JellyboostDiscoverItem> items,
        IReadOnlyDictionary<string, ArrMedia> arr,
        IReadOnlyDictionary<string, string> library)
    {
        var result = new List<JellyboostDiscoverItem>();
        foreach (var source in items)
        {
            var item = source.Clone();
            var key = ArrLibrary.Key(item.MediaType, item.TmdbId);
            item.Status = StatusOf(key, arr, library);
            item.JellyfinId = library.GetValueOrDefault(key);
            item.Download = arr.TryGetValue(key, out var m) ? DownloadSummary.From(m.Queue) : null;
            result.Add(item);
        }

        return result;
    }
}
