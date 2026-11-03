namespace Jellyboost.Discover.Feeds;

/// <summary>A recommended title with its score and the watched title that weighed most.</summary>
public class Candidate
{
    public string Key { get; set; } = string.Empty;
    public double Score { get; set; }
    public string Because { get; set; } = string.Empty;
    /// <summary>That title is a favourite: "because you liked", not "because you watched".</summary>
    public bool BecauseFavorite { get; set; }
}

/// <summary>
/// Merges TMDB's "recommendations" of each watched title: a title scores the sum, over the watched
/// titles recommending it, of their weight times how high it is in their list. Titles recommended
/// by several recent watches come first.
/// </summary>
public static class Recommender
{
    /// <summary>Two TMDB pages of 20 recommendations: the first is worth 1, the 40th 0.025.</summary>
    public const int ListSize = 40;

    /// <summary>Cards a row shows at most for one watched title before the others get a turn.</summary>
    public const int MaxPerSource = 4;

    /// <param name="recsBySeed">Seed key ("movie:123") -> recommended keys, best first.</param>
    public static List<Candidate> Rank(IReadOnlyList<Seed> seeds, IReadOnlyDictionary<string, List<string>> recsBySeed, IReadOnlySet<string> watched)
    {
        var seedKeys = seeds.Select(s => s.Key).ToHashSet();
        var scores = new Dictionary<string, (double Score, double Best, Seed Because)>();
        foreach (var seed in seeds)
        {
            if (!recsBySeed.TryGetValue(seed.Key, out var recs))
            {
                continue;
            }

            for (var rank = 0; rank < recs.Count; rank++)
            {
                var key = recs[rank];
                if (watched.Contains(key) || seedKeys.Contains(key))
                {
                    continue;
                }

                var part = seed.Weight * (1 - (double)Math.Min(rank, ListSize - 1) / ListSize);
                (double Score, double Best, Seed Because) cur = scores.GetValueOrDefault(key, (0d, 0d, seed));
                scores[key] = (cur.Score + part, Math.Max(cur.Best, part), part > cur.Best ? seed : cur.Because);
            }
        }

        return scores
            .Select(p => new Candidate { Key = p.Key, Score = p.Value.Score, Because = p.Value.Because.Title, BecauseFavorite = p.Value.Because.Favorite })
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Key, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Keeps the order but moves an item past the others once <paramref name="maxPerSource"/> items
    /// of the same source came before it, so one watched title with many matches (a franchise in
    /// the library) does not fill the row. Overflow keeps its order, behind every capped-in item.
    /// </summary>
    public static List<T> Diversify<T>(IEnumerable<T> items, Func<T, string> source, int maxPerSource)
    {
        var counts = new Dictionary<string, int>();
        var first = new List<T>();
        var overflow = new List<T>();
        foreach (var item in items)
        {
            var key = source(item);
            var n = counts.GetValueOrDefault(key);
            counts[key] = n + 1;
            (n < maxPerSource ? first : overflow).Add(item);
        }

        first.AddRange(overflow);
        return first;
    }

    /// <summary>
    /// <see cref="Diversify"/>, with the <paramref name="demoted"/> items (archived titles, which need
    /// a restore before they play) after all the others.
    /// </summary>
    public static List<T> Diversify<T>(IEnumerable<T> items, Func<T, string> source, Func<T, bool> demoted, int maxPerSource)
    {
        var list = items.ToList();
        var result = Diversify(list.Where(i => !demoted(i)), source, maxPerSource);
        result.AddRange(Diversify(list.Where(demoted), source, maxPerSource));
        return result;
    }
}
