using System.Text.Json.Serialization;

namespace Jellyboost.Releases;

/// <summary>The latest walk (search for a better version) of an item, as arr-releases reports it (<c>walk_view</c> in api.py).</summary>
public sealed class ReleasesWalk
{
    /// <summary>Gets or sets the walk id.</summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>Gets or sets queued, searching, downloading, verifying, importing, done, cancelled or failed.</summary>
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

/// <summary>French dub knowledge of a title.</summary>
public sealed class ReleasesDub
{
    /// <summary>Gets or sets yes, none or unknown.</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "unknown";

    /// <summary>Gets or sets a value indicating whether a dub check is running.</summary>
    [JsonPropertyName("checking")]
    public bool Checking { get; set; }
}

/// <summary>One item of POST /lookup (<c>item_view</c> in api.py). Only the fields Jellyboost uses.</summary>
public sealed class ReleasesItem
{
    /// <summary>Gets or sets radarr or sonarr.</summary>
    [JsonPropertyName("app")]
    public string App { get; set; } = string.Empty;

    /// <summary>Gets or sets the arr-releases item id (the movie or episode id in the arr).</summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>Gets or sets the title of the movie or episode.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>Gets or sets the series title.</summary>
    [JsonPropertyName("seriesTitle")]
    public string? SeriesTitle { get; set; }

    /// <summary>Gets or sets the season.</summary>
    [JsonPropertyName("season")]
    public int? Season { get; set; }

    /// <summary>Gets or sets the episode.</summary>
    [JsonPropertyName("episode")]
    public int? Episode { get; set; }

    /// <summary>Gets or sets the path of the file in the arr's namespace (<c>path</c> in <c>item_view</c>); null when the item has none.</summary>
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    /// <summary>Gets or sets the original language of the title.</summary>
    [JsonPropertyName("originalLanguage")]
    public string? OriginalLanguage { get; set; }

    /// <summary>Gets or sets the measured tier of the file (1 is best, 6 is below the floor); null = unknown.</summary>
    [JsonPropertyName("tier")]
    public int? Tier { get; set; }

    /// <summary>Gets or sets the tier relative to what exists (without a French dub the French-audio tiers do not count).</summary>
    [JsonPropertyName("effectiveTier")]
    public int? EffectiveTier { get; set; }

    /// <summary>Gets or sets the French dub knowledge.</summary>
    [JsonPropertyName("dub")]
    public ReleasesDub? Dub { get; set; }

    /// <summary>Gets or sets the latest walk of the item.</summary>
    [JsonPropertyName("walk")]
    public ReleasesWalk? Walk { get; set; }
}

/// <summary>One thing "Out of sync" put back (<c>POST /revert</c>).</summary>
public sealed class ReleasesRevert
{
    /// <summary>Gets or sets the id of what was added (arr-releases alignment id).</summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>Gets or sets subs (an added subtitle file) or dub (a merged dub track).</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the language that was added (english, french).</summary>
    [JsonPropertyName("lang")]
    public string? Lang { get; set; }

    /// <summary>Gets or sets reverted (done), reverting (the previous file is being put back), no-backup or dry-run.</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;
}

/// <summary>A walk that was queued by POST /walks.</summary>
public sealed class ReleasesWalkTicket
{
    /// <summary>Gets or sets the walk id.</summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>Gets or sets a value indicating whether the walk is new (false = one was already running for the item).</summary>
    [JsonPropertyName("created")]
    public bool Created { get; set; }
}
