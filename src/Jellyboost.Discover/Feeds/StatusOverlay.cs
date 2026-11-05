using Jellyboost.Discover.Grab;
using Jellyboost.Grab;

namespace Jellyboost.Discover.Feeds;

/// <summary>Sets <see cref="DiscoverItem.Status"/> from jellyboost-grab and the local Jellyfin library.</summary>
public static class StatusOverlay
{
    /// <summary>
    /// A title as jellyboost-grab sees it: available (movie file, or every episode there), partial (some episodes), requested
    /// (wanted, nothing yet) or missing.
    /// </summary>
    public static string FromGrab(GrabMedia m)
    {
        if (m.MediaType == "movie")
        {
            return m.HasFile ? ItemStatus.Available : m.Wanted ? ItemStatus.Requested : ItemStatus.Missing;
        }

        if (!m.HasFile)
        {
            return m.Wanted || m.Episodes.Wanted > 0 ? ItemStatus.Requested : ItemStatus.Missing;
        }

        // every episode that has aired is there: the whole series is
        return m.Complete ? ItemStatus.Available : ItemStatus.Partial;
    }

    /// <summary>One season, for the dialog.</summary>
    public static string SeasonStatus(GrabSeason s)
        => s.Complete ? ItemStatus.Available
            : s.Wanted ? ItemStatus.Requested
            : s.OnDisk > 0 ? ItemStatus.Partial
            : ItemStatus.Missing;

    /// <summary>Status of one title ("movie:123"), the same way <see cref="Apply"/> computes it.</summary>
    public static string StatusOf(string key, IReadOnlyDictionary<string, GrabMedia> grab, IReadOnlyDictionary<string, string> library)
    {
        var status = grab.TryGetValue(key, out var m) ? FromGrab(m) : ItemStatus.Missing;
        // in Jellyfin counts as there, unless jellyboost-grab knows only some episodes are
        return library.ContainsKey(key) && status != ItemStatus.Partial ? ItemStatus.Available : status;
    }

    /// <summary>Every title that is not "missing", grouped by status (what the UI polls to keep badges live).</summary>
    public static Dictionary<string, List<string>> All(IReadOnlyDictionary<string, GrabMedia> grab, IReadOnlyDictionary<string, string> library)
    {
        var result = new Dictionary<string, List<string>>
        {
            [ItemStatus.Available] = new(),
            [ItemStatus.Partial] = new(),
            [ItemStatus.Requested] = new(),
        };
        foreach (var key in grab.Keys.Concat(library.Keys).Distinct())
        {
            var status = StatusOf(key, grab, library);
            if (status != ItemStatus.Missing)
            {
                result[status].Add(key);
            }
        }

        return result;
    }

    public static List<JellyboostDiscoverItem> Apply(
        IEnumerable<JellyboostDiscoverItem> items,
        IReadOnlyDictionary<string, GrabMedia> grab,
        IReadOnlyDictionary<string, string> library)
    {
        var result = new List<JellyboostDiscoverItem>();
        foreach (var source in items)
        {
            var item = source.Clone();
            var key = GrabLibrary.Key(item.MediaType, item.TmdbId);
            item.Status = StatusOf(key, grab, library);
            item.JellyfinId = library.GetValueOrDefault(key);
            item.Download = grab.TryGetValue(key, out var m) ? DownloadSummary.From(m.Queue) : null;
            result.Add(item);
        }

        return result;
    }
}
