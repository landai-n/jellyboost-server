using System.Text.Json.Serialization;

namespace Jellyboost.Releases;

/// <summary>
/// A search for a better version that is running for a file: an upgrade download of jellyboost-grab (the walk id is the download id).
/// jellyboost-grab keeps no history of finished walks, so a walk is only ever seen while it runs.
/// </summary>
public sealed class ReleasesWalk
{
    /// <summary>Gets or sets the walk id.</summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>Gets or sets queued, downloading, verifying (the download is complete) or importing.</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    /// <summary>Gets or sets the tier the walk started from.</summary>
    [JsonPropertyName("startTier")]
    public int? StartTier { get; set; }

    /// <summary>Gets or sets the best tier reached so far.</summary>
    [JsonPropertyName("currentTier")]
    public int? CurrentTier { get; set; }

    /// <summary>Gets or sets the number of releases tried.</summary>
    [JsonPropertyName("attempts")]
    public int? Attempts { get; set; }

    /// <summary>Gets or sets the download progress, 0 to 100.</summary>
    [JsonPropertyName("progress")]
    public double? Progress { get; set; }

    /// <summary>Gets or sets what the walk is doing.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    /// <summary>Whether a walk status means the walk is still running.</summary>
    /// <param name="status">The status.</param>
    /// <returns>True for queued, searching, downloading, verifying and importing.</returns>
    public static bool IsActiveStatus(string? status) => status is "queued" or "searching" or "downloading" or "verifying" or "importing";

    /// <summary>Gets a value indicating whether the walk is still running.</summary>
    [JsonIgnore]
    public bool IsActive => IsActiveStatus(Status);
}

/// <summary>French dub knowledge of a title (only the tiers measured here from a file's tracks carry it).</summary>
public sealed class ReleasesDub
{
    /// <summary>Gets or sets yes, none or unknown.</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "unknown";

    /// <summary>Gets or sets a value indicating whether a dub check is running.</summary>
    [JsonPropertyName("checking")]
    public bool Checking { get; set; }
}

/// <summary>One file of a lookup, with what is known about its title. Only the fields Jellyboost uses.</summary>
public sealed class ReleasesItem
{
    /// <summary>Gets or sets movie or series.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the file id in jellyboost-grab (0 for a tier worked out here).</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the title id in jellyboost-grab.</summary>
    public int? TitleId { get; set; }

    /// <summary>Gets or sets the episode id in jellyboost-grab.</summary>
    public int? EpisodeId { get; set; }

    /// <summary>Gets or sets the title of the movie or episode.</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the series title.</summary>
    public string? SeriesTitle { get; set; }

    /// <summary>Gets or sets the season.</summary>
    public int? Season { get; set; }

    /// <summary>Gets or sets the episode.</summary>
    public int? Episode { get; set; }

    /// <summary>Gets or sets the path of the file as Jellyfin sees it; null when the item has none.</summary>
    public string? Path { get; set; }

    /// <summary>Gets or sets the original language of the title.</summary>
    public string? OriginalLanguage { get; set; }

    /// <summary>Gets or sets the measured tier of the file (1 is best, 6 is below the floor); null = unknown.</summary>
    public int? Tier { get; set; }

    /// <summary>
    /// Gets or sets the tier relative to what exists. jellyboost-grab measures the tier against the household's languages and
    /// decides itself what can be had, so for a file it reports this is the tier; the French-dub rule only shapes tiers worked out here.
    /// </summary>
    public int? EffectiveTier { get; set; }

    /// <summary>Gets or sets the French dub knowledge; null for a file jellyboost-grab reports.</summary>
    public ReleasesDub? Dub { get; set; }

    /// <summary>Gets or sets the search for a better version that is running for the file.</summary>
    public ReleasesWalk? Walk { get; set; }
}

/// <summary>One thing "Out of sync" put back.</summary>
public sealed class ReleasesRevert
{
    /// <summary>Gets or sets the id of the replaced file that was put back.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets subs or dub when the caller named it; file when the whole previous file was put back.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the language that was added (not known any more: always null).</summary>
    public string? Lang { get; set; }

    /// <summary>Gets or sets reverted.</summary>
    public string Status { get; set; } = string.Empty;
}

/// <summary>What starting the searches for a better version did.</summary>
/// <param name="Started">Searches that started a download.</param>
/// <param name="AlreadyRunning">Files for which a download was running already.</param>
/// <param name="NothingBetter">Searches that found nothing better, or nothing.</param>
public readonly record struct ReleasesSearchSummary(int Started, int AlreadyRunning, int NothingBetter);
