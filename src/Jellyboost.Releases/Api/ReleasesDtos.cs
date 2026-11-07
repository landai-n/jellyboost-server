namespace Jellyboost.Releases.Api;

/// <summary>The search for a better version of one title, as far as it has gone.</summary>
public class JellyboostReleasesWalk
{
    /// <summary>Gets or sets the walk id.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets queued, searching, downloading, verifying, importing, done, cancelled or failed.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the walk is still running.</summary>
    public bool Active { get; set; }

    /// <summary>Gets or sets the tier the walk started from.</summary>
    public int? StartTier { get; set; }

    /// <summary>Gets or sets the best tier reached so far.</summary>
    public int? CurrentTier { get; set; }

    /// <summary>Gets or sets how many releases were tried.</summary>
    public int? Attempts { get; set; }

    /// <summary>Gets or sets the download progress, 0 to 100.</summary>
    public double? Progress { get; set; }

    /// <summary>Gets or sets what the walk is doing.</summary>
    public string? Message { get; set; }
}

/// <summary>The tier of one movie or episode file.</summary>
public class JellyboostReleasesTier
{
    /// <summary>Gets or sets movie or series.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the title (series, season and episode for an episode).</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the measured tier, 1 (best) to 6 (below the floor); null = unknown.</summary>
    public int? Tier { get; set; }

    /// <summary>Gets or sets the tier relative to what exists (without a French dub the French-audio tiers do not count); null = unknown.</summary>
    public int? EffectiveTier { get; set; }

    /// <summary>Gets or sets whether a French dub exists: yes, none or unknown.</summary>
    public string? DubStatus { get; set; }

    /// <summary>Gets or sets a value indicating whether the tier comes from the snapshot taken when the file was archived.</summary>
    public bool FromSnapshot { get; set; }

    /// <summary>Gets or sets when that snapshot was taken.</summary>
    public DateTimeOffset? SnapshotAt { get; set; }

    /// <summary>Gets or sets a value indicating whether the tier was worked out by Jellyboost from the tracks of the file (jellyboost-grab does not track it).</summary>
    public bool Measured { get; set; }

    /// <summary>Gets or sets the latest search for a better version.</summary>
    public JellyboostReleasesWalk? Walk { get; set; }
}

/// <summary>Counts over the files of an item.</summary>
public class JellyboostReleasesSummary
{
    /// <summary>Gets or sets how many files jellyboost-grab (or an archive snapshot) knows.</summary>
    public int Known { get; set; }

    /// <summary>Gets or sets how many of them have no measured tier.</summary>
    public int Unknown { get; set; }

    /// <summary>Gets or sets the worst tier among the known files; null = none measured.</summary>
    public int? WorstTier { get; set; }

    /// <summary>Gets or sets a value indicating whether at least one file is below the best tier.</summary>
    public bool CanImprove { get; set; }

    /// <summary>Gets or sets how many searches are running.</summary>
    public int ActiveWalks { get; set; }

    /// <summary>Gets or sets the number of files per tier (keys "1" to "6").</summary>
    public Dictionary<string, int> ByTier { get; set; } = new();
}

/// <summary>What jellyboost-grab says about the quality tier of an item (movie, episode, season or series).</summary>
public class JellyboostReleasesItem
{
    /// <summary>Gets or sets the library item.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets how many media files the item has.</summary>
    public int FileCount { get; set; }

    /// <summary>Gets or sets how many of them are on the archive disk right now.</summary>
    public int ArchivedCount { get; set; }

    /// <summary>Gets or sets live (jellyboost-grab answered), snapshot (only the archive's record is left), measured (worked out from the tracks of the files) or none (nothing known).</summary>
    public string Source { get; set; } = "none";

    /// <summary>
    /// Gets or sets the tier ladder of the title: standard, or the dub language the title is in (french, else its ISO 639-1 code).
    /// The tier numbers mean different things on each.
    /// </summary>
    public string Ladder { get; set; } = "standard";

    /// <summary>Gets or sets the ISO 639-1 code of the dub language the title is in (its tiers then need that audio); null on the standard ladder.</summary>
    public string? LadderLanguage { get; set; }

    /// <summary>Gets or sets the languages jellyboost-grab wants audio in besides the original, most important first (ISO 639-1).</summary>
    public string[] DubLanguages { get; set; } = [];

    /// <summary>Gets or sets the languages jellyboost-grab wants subtitles in, most important first; the first one is required (ISO 639-1).</summary>
    public string[] SubLanguages { get; set; } = [];

    /// <summary>Gets or sets the tiers better than the worst one, best first.</summary>
    public int[] BetterTiers { get; set; } = [];

    /// <summary>Gets or sets the counts.</summary>
    public JellyboostReleasesSummary Summary { get; set; } = new();

    /// <summary>Gets or sets what the item is waiting for before the search can start; null when nothing is pending.</summary>
    public JellyboostReleasesPreparing? Preparing { get; set; }

    /// <summary>Gets or sets the tier of each file known (at most 200).</summary>
    public JellyboostReleasesTier[] Items { get; set; } = [];
}

/// <summary>A search that has been asked for and is getting its files ready; it starts by itself.</summary>
public class JellyboostReleasesPreparing
{
    /// <summary>Gets or sets restoring (the files are being brought back to the library disk) or waiting-for-grab (they are back; jellyboost-grab must measure them again).</summary>
    public string Phase { get; set; } = string.Empty;

    /// <summary>Gets or sets how many files the item has.</summary>
    public int Files { get; set; }

    /// <summary>Gets or sets how many of them are ready on the library disk.</summary>
    public int FilesReady { get; set; }
}

/// <summary>Result of starting a search.</summary>
public class JellyboostReleasesSearchResult
{
    /// <summary>Gets or sets how many searches were started.</summary>
    public int Started { get; set; }

    /// <summary>Gets or sets how many were already running.</summary>
    public int AlreadyRunning { get; set; }

    /// <summary>Gets or sets how many searches found nothing better.</summary>
    public int NothingBetter { get; set; }

    /// <summary>Gets or sets the item as it is now.</summary>
    public JellyboostReleasesItem Item { get; set; } = new();
}

/// <summary>Result of cancelling the searches.</summary>
public class JellyboostReleasesCancelResult
{
    /// <summary>Gets or sets how many searches were cancelled.</summary>
    public int Cancelled { get; set; }
}

/// <summary>Result of "Out of sync".</summary>
public class JellyboostReleasesRevertResult
{
    /// <summary>Gets or sets what was put back: the file from before a merge, labelled with the kind the player named (subs, dub) or file.</summary>
    public IReadOnlyList<JellyboostReleasesReverted> Reverted { get; set; } = [];
}

/// <summary>One thing "Out of sync" put back.</summary>
public class JellyboostReleasesReverted
{
    /// <summary>Gets or sets subs or dub as the player named it, or file.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the language; null (jellyboost-grab does not say which track a merge added).</summary>
    public string? Language { get; set; }

    /// <summary>Gets or sets reverted.</summary>
    public string Status { get; set; } = string.Empty;
}

/// <summary>Why a request failed.</summary>
public class JellyboostReleasesError
{
    /// <summary>Gets or sets a stable code: not-configured, unreachable, unauthorized, not-found, bad-request, already-best, no-files, nothing-to-undo.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Gets or sets a message for the user.</summary>
    public string Message { get; set; } = string.Empty;
}
