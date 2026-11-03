namespace Jellyboost.Discover.Feeds;

public class Top10Entry
{
    /// <summary>"movie" or "tv".</summary>
    public string MediaType { get; set; } = "movie";
    public int Rank { get; set; }
    public string ShowTitle { get; set; } = string.Empty;
    public string? SeasonTitle { get; set; }
    public int? TmdbId { get; set; }
}

public class Top10Snapshot
{
    public string Region { get; set; } = string.Empty;
    public string Week { get; set; } = string.Empty;
    public DateTime FetchedAt { get; set; }
    public List<Top10Entry> Entries { get; set; } = new();
}

/// <summary>
/// Parses Netflix's all-weeks-countries.tsv (columns: country_name, country_iso2, week, category,
/// weekly_rank, show_title, season_title, cumulative_weeks_in_top_10) and keeps the latest week
/// of one country.
/// </summary>
public static class NetflixTop10Parser
{
    public static async Task<Top10Snapshot> ParseAsync(TextReader reader, string region, CancellationToken ct)
    {
        var header = await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? throw new FormatException("empty TSV");
        var cols = header.Split('\t');
        int Col(string name)
        {
            var i = Array.IndexOf(cols, name);
            return i >= 0 ? i : throw new FormatException($"TSV has no '{name}' column");
        }

        int iIso = Col("country_iso2"), iWeek = Col("week"), iCat = Col("category"),
            iRank = Col("weekly_rank"), iShow = Col("show_title"), iSeason = Col("season_title");
        var maxCol = new[] { iIso, iWeek, iCat, iRank, iShow, iSeason }.Max();

        var latest = string.Empty;
        var entries = new List<Top10Entry>();
        string? line;
        while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
        {
            var f = line.Split('\t');
            if (f.Length <= maxCol || !string.Equals(f[iIso], region, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var week = f[iWeek];
            var cmp = string.CompareOrdinal(week, latest); // ISO dates sort lexically
            if (cmp < 0)
            {
                continue;
            }

            if (cmp > 0)
            {
                latest = week;
                entries.Clear();
            }

            if (!int.TryParse(f[iRank], out var rank))
            {
                continue;
            }

            var season = f[iSeason];
            entries.Add(new Top10Entry
            {
                MediaType = f[iCat].StartsWith("TV", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie",
                Rank = rank,
                ShowTitle = f[iShow].Trim(),
                SeasonTitle = string.IsNullOrWhiteSpace(season) || season == "N/A" ? null : season.Trim(),
            });
        }

        return new Top10Snapshot
        {
            Region = region.ToUpperInvariant(),
            Week = latest,
            FetchedAt = DateTime.UtcNow,
            Entries = entries.OrderBy(e => e.MediaType).ThenBy(e => e.Rank).ToList(),
        };
    }
}
