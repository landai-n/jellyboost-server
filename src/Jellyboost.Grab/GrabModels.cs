using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyboost.Grab;

// The JSON of jellyboost-grab's API (nas/jellyboost-grab/BUILD.md, "D. API and process"), as far as Jellyboost reads it.
// Every property is optional on the wire: a field the service leaves out keeps its default.

/// <summary>Episode counts of a title (<c>episodes</c> of a title summary).</summary>
public sealed class GrabEpisodeCounts
{
    /// <summary>Gets or sets the episodes TMDB lists.</summary>
    [JsonPropertyName("total")]
    public int Total { get; set; }

    /// <summary>Gets or sets the episodes that have aired.</summary>
    [JsonPropertyName("aired")]
    public int Aired { get; set; }

    /// <summary>Gets or sets the episodes with a file.</summary>
    [JsonPropertyName("onDisk")]
    public int OnDisk { get; set; }

    /// <summary>Gets or sets the episodes flagged wanted.</summary>
    [JsonPropertyName("wanted")]
    public int Wanted { get; set; }
}

/// <summary>
/// <c>episodes</c> of a title: the counts in a summary, the list of episodes in a full title. The counts of a list are worked out
/// from it.
/// </summary>
[JsonConverter(typeof(GrabEpisodesConverter))]
public sealed class GrabEpisodes
{
    /// <summary>Gets or sets the counts.</summary>
    public GrabEpisodeCounts Counts { get; set; } = new();

    /// <summary>Gets or sets the episodes (only on a full title).</summary>
    public List<GrabEpisode> Items { get; set; } = [];
}

/// <summary>Reads <see cref="GrabEpisodes"/> from either shape.</summary>
public sealed class GrabEpisodesConverter : JsonConverter<GrabEpisodes>
{
    /// <inheritdoc />
    public override GrabEpisodes? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartArray:
                var items = JsonSerializer.Deserialize<List<GrabEpisode>>(ref reader, options) ?? [];
                var today = DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                return new GrabEpisodes
                {
                    Items = items,
                    Counts = new GrabEpisodeCounts
                    {
                        Total = items.Count,
                        Aired = items.Count(e => !string.IsNullOrEmpty(e.AirDate) && string.CompareOrdinal(e.AirDate, today) <= 0),
                        OnDisk = items.Count(e => e.File is not null),
                        Wanted = items.Count(e => e.Wanted),
                    },
                };
            case JsonTokenType.StartObject:
                return new GrabEpisodes { Counts = JsonSerializer.Deserialize<GrabEpisodeCounts>(ref reader, options) ?? new() };
            default:
                reader.Skip();
                return new GrabEpisodes();
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, GrabEpisodes value, JsonSerializerOptions options)
    {
        if (value.Items.Count > 0)
        {
            JsonSerializer.Serialize(writer, value.Items, options);
        }
        else
        {
            JsonSerializer.Serialize(writer, value.Counts, options);
        }
    }
}

/// <summary>A movie or series: <c>TitleSummary</c>.</summary>
public class GrabTitleSummary
{
    /// <summary>Gets or sets the title id in jellyboost-grab.</summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>Gets or sets movie or series.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the TMDB id.</summary>
    [JsonPropertyName("tmdbId")]
    public int TmdbId { get; set; }

    /// <summary>Gets or sets the IMDb id.</summary>
    [JsonPropertyName("imdbId")]
    public string? ImdbId { get; set; }

    /// <summary>Gets or sets the name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets the year.</summary>
    [JsonPropertyName("year")]
    public int? Year { get; set; }

    /// <summary>Gets or sets the original language as a tier language key (swedish, french).</summary>
    [JsonPropertyName("originalLanguage")]
    public string? OriginalLanguage { get; set; }

    /// <summary>Gets or sets TMDB's status (Released, Returning Series, Ended).</summary>
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    /// <summary>Gets or sets the release date of a movie (ISO).</summary>
    [JsonPropertyName("releaseDate")]
    public string? ReleaseDate { get; set; }

    /// <summary>Gets or sets a value indicating whether a movie is out, or a series has an aired episode.</summary>
    [JsonPropertyName("available")]
    public bool Available { get; set; }

    /// <summary>Gets or sets a value indicating whether the title is wanted (a series: follows its new episodes).</summary>
    [JsonPropertyName("wanted")]
    public bool Wanted { get; set; }

    /// <summary>Gets or sets library or request.</summary>
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    /// <summary>Gets or sets a value indicating whether a file is in the library.</summary>
    [JsonPropertyName("hasFile")]
    public bool HasFile { get; set; }

    /// <summary>Gets or sets the measured tier of the file (1 is best); null = none.</summary>
    [JsonPropertyName("tier")]
    public int? Tier { get; set; }

    /// <summary>Gets or sets the label of the tier.</summary>
    [JsonPropertyName("tierLabel")]
    public string? TierLabel { get; set; }

    /// <summary>Gets or sets how many of the title's items have a better version asked for and not settled yet (the search, then any dub or subtitle step).</summary>
    [JsonPropertyName("upgradeRequested")]
    public int UpgradeRequested { get; set; }

    /// <summary>Gets or sets the episodes: counts, or the list on a full title.</summary>
    [JsonPropertyName("episodes")]
    public GrabEpisodes Episodes { get; set; } = new();

    /// <summary>Gets or sets a value indicating whether a search for the title is running or due.</summary>
    [JsonPropertyName("searching")]
    public bool Searching { get; set; }

    /// <summary>Gets or sets a value indicating whether a download of the title is running.</summary>
    [JsonPropertyName("downloading")]
    public bool Downloading { get; set; }

    /// <summary>Gets a value indicating whether this is a series.</summary>
    [JsonIgnore]
    public bool IsSeries => string.Equals(Kind, "series", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A file of a title: <c>FileSummary</c>.</summary>
public sealed class GrabFileSummary
{
    /// <summary>Gets or sets the file id.</summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>Gets or sets the path as Jellyfin sees it.</summary>
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    /// <summary>Gets or sets the size in bytes.</summary>
    [JsonPropertyName("size")]
    public long? Size { get; set; }

    /// <summary>Gets or sets the release name.</summary>
    [JsonPropertyName("sceneName")]
    public string? SceneName { get; set; }

    /// <summary>Gets or sets the measured streams.</summary>
    [JsonPropertyName("streams")]
    public JsonElement? Streams { get; set; }

    /// <summary>Gets or sets the measured tier.</summary>
    [JsonPropertyName("tier")]
    public int? Tier { get; set; }

    /// <summary>Gets or sets the label of the tier.</summary>
    [JsonPropertyName("tierLabel")]
    public string? TierLabel { get; set; }

    /// <summary>Gets or sets what the file covers (the household's languages).</summary>
    [JsonPropertyName("covers")]
    public JsonElement? Covers { get; set; }

    /// <summary>Gets or sets current, replaced or deleted.</summary>
    [JsonPropertyName("state")]
    public string State { get; set; } = "current";

    /// <summary>Gets or sets when the file was measured.</summary>
    [JsonPropertyName("measuredAt")]
    public string? MeasuredAt { get; set; }

    /// <summary>Gets or sets the episode of a series file, when the service says (used to pair a replaced file with its episode).</summary>
    [JsonPropertyName("episodeId")]
    public int? EpisodeId { get; set; }

    /// <summary>Gets or sets library, grab or combined, when the service says.</summary>
    [JsonPropertyName("origin")]
    public string? Origin { get; set; }
}

/// <summary>An episode of a full title.</summary>
public sealed class GrabEpisode
{
    /// <summary>Gets or sets the episode id.</summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>Gets or sets the season.</summary>
    [JsonPropertyName("season")]
    public int Season { get; set; }

    /// <summary>Gets or sets the episode number.</summary>
    [JsonPropertyName("episode")]
    public int Episode { get; set; }

    /// <summary>Gets or sets the name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets the air date (ISO).</summary>
    [JsonPropertyName("airDate")]
    public string? AirDate { get; set; }

    /// <summary>Gets or sets a value indicating whether the episode is wanted.</summary>
    [JsonPropertyName("wanted")]
    public bool Wanted { get; set; }

    /// <summary>Gets or sets the current file, if any.</summary>
    [JsonPropertyName("file")]
    public GrabFileSummary? File { get; set; }
}

/// <summary>A season of a full title.</summary>
public sealed class GrabSeason
{
    /// <summary>Gets or sets the season number.</summary>
    [JsonPropertyName("season")]
    public int Season { get; set; }

    /// <summary>Gets or sets a value indicating whether the season is wanted.</summary>
    [JsonPropertyName("wanted")]
    public bool Wanted { get; set; }

    /// <summary>Gets or sets the episodes of the season.</summary>
    [JsonPropertyName("episodes")]
    public int Episodes { get; set; }

    /// <summary>Gets or sets the episodes that have aired.</summary>
    [JsonPropertyName("aired")]
    public int Aired { get; set; }

    /// <summary>Gets or sets the episodes with a file.</summary>
    [JsonPropertyName("onDisk")]
    public int OnDisk { get; set; }

    /// <summary>Gets a value indicating whether every episode is there, or every aired one of a wanted season.</summary>
    [JsonIgnore]
    public bool Complete => (Episodes > 0 && OnDisk >= Episodes) || (Wanted && Aired > 0 && OnDisk >= Aired);
}

/// <summary>A movie or series with its episodes, seasons and active downloads: <c>Title</c>.</summary>
public sealed class GrabTitle : GrabTitleSummary
{
    /// <summary>Gets or sets the seasons.</summary>
    [JsonPropertyName("seasons")]
    public List<GrabSeason> Seasons { get; set; } = [];

    /// <summary>Gets or sets the active downloads of the title.</summary>
    [JsonPropertyName("downloads")]
    public List<GrabDownload> Downloads { get; set; } = [];

    /// <summary>Gets or sets when each item is searched next, and whether a better version is asked for it.</summary>
    [JsonPropertyName("schedule")]
    public List<GrabScheduleItem> Schedule { get; set; } = [];
}

/// <summary>One item of a title's schedule: <c>Title.schedule[]</c>.</summary>
public sealed class GrabScheduleItem
{
    /// <summary>Gets or sets the season; -1 for a movie.</summary>
    [JsonPropertyName("season")]
    public int Season { get; set; }

    /// <summary>Gets or sets the episode; -1 for a movie.</summary>
    [JsonPropertyName("episode")]
    public int Episode { get; set; }

    /// <summary>Gets or sets when a better version was asked for and not settled yet; null = none asked.</summary>
    [JsonPropertyName("upgradeRequestedAt")]
    public string? UpgradeRequestedAt { get; set; }
}

/// <summary>A download: <c>Download</c>.</summary>
public sealed class GrabDownload
{
    /// <summary>Gets or sets the download id.</summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>Gets or sets the title id.</summary>
    [JsonPropertyName("titleId")]
    public int TitleId { get; set; }

    /// <summary>Gets or sets the episodes it brings; empty for a movie.</summary>
    [JsonPropertyName("episodeIds")]
    public List<int> EpisodeIds { get; set; } = [];

    /// <summary>Gets or sets missing, upgrade or donor.</summary>
    [JsonPropertyName("purpose")]
    public string Purpose { get; set; } = string.Empty;

    /// <summary>Gets or sets the release title.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>Gets or sets the indexer.</summary>
    [JsonPropertyName("indexer")]
    public string? Indexer { get; set; }

    /// <summary>Gets or sets queued, downloading, completed, importing, imported, rejected, failed or removed.</summary>
    [JsonPropertyName("state")]
    public string State { get; set; } = "queued";

    /// <summary>Gets or sets the progress as the service keeps it (a percentage, 0 to 100).</summary>
    [JsonPropertyName("progress")]
    public double? Progress { get; set; }

    /// <summary>Gets or sets the size in bytes.</summary>
    [JsonPropertyName("size")]
    public long? Size { get; set; }

    /// <summary>Gets or sets the bytes left.</summary>
    [JsonPropertyName("sizeLeft")]
    public long? SizeLeft { get; set; }

    /// <summary>Gets or sets the rate in bytes per second.</summary>
    [JsonPropertyName("rate")]
    public double? Rate { get; set; }

    /// <summary>Gets or sets the seconds left.</summary>
    [JsonPropertyName("eta")]
    public double? Eta { get; set; }

    /// <summary>Gets or sets the tier label the release is expected to give.</summary>
    [JsonPropertyName("expectedTierLabel")]
    public string? ExpectedTierLabel { get; set; }

    /// <summary>Gets the fraction done, 0 to 1: from the sizes when known, else from the percentage.</summary>
    [JsonIgnore]
    public double Fraction
    {
        get
        {
            if (Size is > 0)
            {
                return Math.Clamp(1 - ((double)Math.Clamp(SizeLeft ?? Size.Value, 0, Size.Value) / Size.Value), 0, 1);
            }

            return Math.Clamp((Progress ?? 0) / 100, 0, 1);
        }
    }

    /// <summary>Gets a value indicating whether the download is still going (not yet imported, rejected, failed or removed).</summary>
    [JsonIgnore]
    public bool IsActive => State is "queued" or "downloading" or "completed" or "importing";
}

/// <summary>A search: <c>Search</c>.</summary>
public sealed class GrabSearch
{
    /// <summary>Gets or sets the search id.</summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>Gets or sets the title id.</summary>
    [JsonPropertyName("titleId")]
    public int TitleId { get; set; }

    /// <summary>Gets or sets the season searched.</summary>
    [JsonPropertyName("season")]
    public int? Season { get; set; }

    /// <summary>Gets or sets the episode searched.</summary>
    [JsonPropertyName("episode")]
    public int? Episode { get; set; }

    /// <summary>Gets or sets missing, upgrade, request or manual.</summary>
    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    /// <summary>Gets or sets downloading, nothing-better, no-results, dry-run or error.</summary>
    [JsonPropertyName("outcome")]
    public string? Outcome { get; set; }

    /// <summary>Gets or sets the download the pick started, when the service says.</summary>
    [JsonPropertyName("downloadId")]
    public int? DownloadId { get; set; }

    /// <summary>Gets a value indicating whether the search started a download.</summary>
    [JsonIgnore]
    public bool Started => string.Equals(Outcome, "downloading", StringComparison.Ordinal);
}

/// <summary>One path of <c>POST /lookup</c>.</summary>
public sealed class GrabLookupItem
{
    /// <summary>Gets or sets the path asked about (as Jellyfin sees it).</summary>
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    /// <summary>Gets or sets the title id; null when jellyboost-grab does not know the path.</summary>
    [JsonPropertyName("titleId")]
    public int? TitleId { get; set; }

    /// <summary>Gets or sets the episode id of a series file.</summary>
    [JsonPropertyName("episodeId")]
    public int? EpisodeId { get; set; }

    /// <summary>Gets or sets the file id.</summary>
    [JsonPropertyName("fileId")]
    public int? FileId { get; set; }

    /// <summary>Gets or sets the measured tier.</summary>
    [JsonPropertyName("tier")]
    public int? Tier { get; set; }

    /// <summary>Gets or sets the label of the tier.</summary>
    [JsonPropertyName("tierLabel")]
    public string? TierLabel { get; set; }

    /// <summary>Gets or sets the measured streams.</summary>
    [JsonPropertyName("streams")]
    public JsonElement? Streams { get; set; }

    /// <summary>Gets or sets what the file covers.</summary>
    [JsonPropertyName("covers")]
    public JsonElement? Covers { get; set; }

    /// <summary>Gets or sets the tier relative to what exists (without a French dub, T3 to T5 count as T1 to T3); null from a grab before 1.5.5.</summary>
    [JsonPropertyName("effectiveTier")]
    public int? EffectiveTier { get; set; }

    /// <summary>Gets a value indicating whether jellyboost-grab knows the file.</summary>
    [JsonIgnore]
    public bool Known => TitleId is not null && FileId is not null;
}

/// <summary>What <c>PATCH /titles/{id}</c> changes; null leaves a setting alone.</summary>
public sealed class GrabPatch
{
    /// <summary>Gets or sets the wanted flag of the title (a movie: wanted; a series: follows new episodes).</summary>
    [JsonPropertyName("wanted")]
    public bool? Wanted { get; set; }

    /// <summary>Gets or sets the follow flag of a series.</summary>
    [JsonPropertyName("follow")]
    public bool? Follow { get; set; }

    /// <summary>Gets or sets the wanted flag by season number.</summary>
    [JsonPropertyName("seasons")]
    public Dictionary<string, bool>? Seasons { get; set; }

    /// <summary>Gets or sets the wanted flag by episode id.</summary>
    [JsonPropertyName("episodes")]
    public Dictionary<string, bool>? Episodes { get; set; }
}

/// <summary>The answer of <c>GET /health</c>.</summary>
public sealed class GrabHealth
{
    /// <summary>Gets or sets a value indicating whether the service is up.</summary>
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    /// <summary>Gets or sets the number of titles it knows.</summary>
    [JsonPropertyName("titles")]
    public int Titles { get; set; }

    /// <summary>Gets or sets the number of files it knows.</summary>
    [JsonPropertyName("files")]
    public int Files { get; set; }

    /// <summary>Gets or sets the number of active downloads.</summary>
    [JsonPropertyName("downloadsActive")]
    public int DownloadsActive { get; set; }

    /// <summary>Gets or sets a value indicating whether the service only pretends (nothing is downloaded or moved).</summary>
    [JsonPropertyName("dryRun")]
    public bool DryRun { get; set; }
}
