namespace Jellyboost.Discover.Feeds;

/// <summary>When each title was first seen in a provider catalogue.</summary>
public class CatalogState
{
    /// <summary>Date of the last complete snapshot run (yyyy-MM-dd).</summary>
    public string? LastRun { get; set; }

    /// <summary>"8:movie" -> date of the baseline snapshot (yyyy-MM-dd).</summary>
    public Dictionary<string, string> Baselines { get; set; } = new();
    /// <summary>"8:movie" -> tmdbId -> first-seen date (yyyy-MM-dd); null for titles of the baseline snapshot.</summary>
    public Dictionary<string, Dictionary<int, string?>> FirstSeen { get; set; } = new();
}

/// <summary>
/// TMDB doesn't say when a title arrived on a service, so we diff daily snapshots: the first
/// snapshot of a catalogue is a baseline (nothing is "new"), later ones date the newcomers.
/// </summary>
public static class CatalogTracker
{
    public static string Key(int providerId, string mediaType) => $"{providerId}:{mediaType}";

    /// <returns>How many titles were new in this snapshot (0 for a baseline).</returns>
    public static int Record(CatalogState state, int providerId, string mediaType, IEnumerable<int> tmdbIds, DateOnly today)
    {
        var key = Key(providerId, mediaType);
        var day = today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (!state.FirstSeen.TryGetValue(key, out var seen))
        {
            state.FirstSeen[key] = seen = new Dictionary<int, string?>();
        }

        var baseline = !state.Baselines.ContainsKey(key);
        var added = 0;
        foreach (var id in tmdbIds)
        {
            if (seen.ContainsKey(id))
            {
                continue;
            }

            seen[id] = baseline ? null : day;
            if (!baseline)
            {
                added++;
            }
        }

        if (baseline)
        {
            state.Baselines[key] = day;
        }

        return added;
    }

    public static bool HasBaseline(CatalogState state, int providerId, string mediaType)
        => state.Baselines.ContainsKey(Key(providerId, mediaType));

    /// <summary>Titles first seen within <paramref name="days"/> days, newest first.</summary>
    public static List<(int TmdbId, string FirstSeen)> Recent(CatalogState state, int providerId, string mediaType, int days, DateOnly today)
    {
        if (!state.FirstSeen.TryGetValue(Key(providerId, mediaType), out var seen))
        {
            return new();
        }

        var since = today.AddDays(-days).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        return seen
            .Where(kv => kv.Value is not null && string.CompareOrdinal(kv.Value, since) >= 0)
            .Select(kv => (kv.Key, kv.Value!))
            .OrderByDescending(x => x.Item2)
            .ToList();
    }
}
