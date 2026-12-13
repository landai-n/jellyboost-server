namespace Jellyboost.Prune.Api;

/// <summary>A title announced as leaving Jellyboost soon, or what became of it.</summary>
public class JellyboostPruneNotice
{
    /// <summary>Gets or sets the notice id (what Keep takes).</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets <c>movie</c> or <c>season</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the library item: the movie or the season.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the series of a season.</summary>
    public Guid? SeriesId { get; set; }

    /// <summary>Gets or sets the title (a season: "Series S01").</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the name of the series of a season, when the library still has it.</summary>
    public string? SeriesName { get; set; }

    /// <summary>Gets or sets the number of a season, when the library still has it.</summary>
    public int? SeasonNumber { get; set; }

    /// <summary>Gets or sets the size of the files in bytes.</summary>
    public long Bytes { get; set; }

    /// <summary>Gets or sets when it was announced (UTC).</summary>
    public DateTime AnnouncedAt { get; set; }

    /// <summary>Gets or sets when it will be deleted (UTC).</summary>
    public DateTime PruneAt { get; set; }

    /// <summary>Gets or sets the days left, rounded up: 0 = today, 1 = tomorrow.</summary>
    public int DaysLeft { get; set; }

    /// <summary>Gets or sets pending, kept, pruned or cancelled-by-system.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the calling user may keep it.</summary>
    public bool CanKeep { get; set; }

    /// <summary>Gets or sets when the state changed away from pending (UTC).</summary>
    public DateTime? ResolvedAt { get; set; }

    /// <summary>Gets or sets who kept it (administrator views only).</summary>
    public string? ResolvedByName { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the calling user is the one who resolved it: who kept it, or whose "Keep forever" withdrew
    /// it. Only that person, or an administrator, may undo a keep.
    /// </summary>
    public bool ResolvedByYou { get; set; }

    /// <summary>Gets or sets why it was withdrawn (administrator views only).</summary>
    public string? Reason { get; set; }

    /// <summary>Gets or sets what the last attempt ran into (administrator views only).</summary>
    public string? Note { get; set; }

    /// <summary>Gets or sets the bytes freed when it was deleted (administrator views only).</summary>
    public long FreedBytes { get; set; }

    /// <summary>Gets or sets the kept notice this one replaces.</summary>
    public Guid? ReplacesNoticeId { get; set; }

    /// <summary>Gets or sets a value indicating whether the calling user may keep this title forever (and it is not yet).</summary>
    public bool CanKeepForever { get; set; }

    /// <summary>Gets or sets a value indicating whether this title is kept forever (a season: or its series).</summary>
    public bool KeptForever { get; set; }
}

/// <summary>Where a title stands with "Keep forever" (what the Keep forever button reads and what changing it returns).</summary>
public class JellyboostPruneKeepForeverState
{
    /// <summary>Gets or sets the title the flag lives on: the movie, the series or the season (an episode resolves to its season).</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets <c>movie</c>, <c>series</c> or <c>season</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether automatic pruning is switched on (the button is hidden otherwise).</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets a value indicating whether pruning will never delete it.</summary>
    public bool Kept { get; set; }

    /// <summary>Gets or sets a value indicating whether it is only kept through its series (release the series instead).</summary>
    public bool Inherited { get; set; }

    /// <summary>Gets or sets a value indicating whether the calling user may change it.</summary>
    public bool CanChange { get; set; }

    /// <summary>Gets or sets who kept it.</summary>
    public string? KeptByName { get; set; }

    /// <summary>Gets or sets when it was kept (UTC).</summary>
    public DateTime? KeptAt { get; set; }

    /// <summary>Gets or sets a value indicating whether the calling user is the one who kept it (its own flag, or its series').</summary>
    public bool KeptByYou { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether setting it found it already kept (by anyone, itself or through its series): nothing
    /// changed. Only the answer to setting it carries it; reads leave it false.
    /// </summary>
    public bool AlreadyKept { get; set; }

    /// <summary>Gets or sets the notices announced in place of those withdrawn by setting it (empty otherwise).</summary>
    public JellyboostPruneNotice[] Replacements { get; set; } = [];
}

/// <summary>The request of the batch read of "Keep forever".</summary>
public class JellyboostPruneKeepForeverStatesRequest
{
    /// <summary>Gets or sets the titles (movies, series, seasons); at most 500.</summary>
    public Guid[] ItemIds { get; set; } = [];
}

/// <summary>Whether one title is kept forever (the batch read).</summary>
public class JellyboostPruneKeepForeverFlag
{
    /// <summary>Gets or sets a value indicating whether pruning will never delete it.</summary>
    public bool Kept { get; set; }

    /// <summary>Gets or sets a value indicating whether it is only kept through its series.</summary>
    public bool Inherited { get; set; }
}

/// <summary>Where many titles stand with "Keep forever": what the buttons of cards and lists read, in one request.</summary>
public class JellyboostPruneKeepForeverStates
{
    /// <summary>Gets or sets a value indicating whether the calling user may change it.</summary>
    public bool CanChange { get; set; }

    /// <summary>Gets or sets a value indicating whether automatic pruning is switched on.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the state of each movie, series and season the user can see, by item id (32 hex digits). Other ids are absent.</summary>
    public Dictionary<string, JellyboostPruneKeepForeverFlag> Kept { get; set; } = [];
}

/// <summary>One entry of the "Keep forever" list (administrators).</summary>
public class JellyboostPruneKeepForeverEntry
{
    /// <summary>Gets or sets the movie, series or season.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets <c>movie</c>, <c>series</c> or <c>season</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the title (a season: "Series S01").</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets who kept it.</summary>
    public string? KeptByName { get; set; }

    /// <summary>Gets or sets when it was kept (UTC).</summary>
    public DateTime KeptAt { get; set; }

    /// <summary>Gets or sets a value indicating whether it is kept now.</summary>
    public bool Active { get; set; }

    /// <summary>Gets or sets who released it.</summary>
    public string? RemovedByName { get; set; }

    /// <summary>Gets or sets when it was released (UTC).</summary>
    public DateTime? RemovedAt { get; set; }
}

/// <summary>The notices a user may see.</summary>
public class JellyboostPruneNotices
{
    /// <summary>Gets or sets a value indicating whether the calling user may keep titles.</summary>
    public bool CanKeep { get; set; }

    /// <summary>Gets or sets the notices, soonest first.</summary>
    public JellyboostPruneNotice[] Notices { get; set; } = [];
}

/// <summary>The result of Keep.</summary>
public class JellyboostPruneKeepResult
{
    /// <summary>Gets or sets the notice, now kept.</summary>
    public JellyboostPruneNotice? Kept { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the title was already kept before this request: nothing changed, no replacement was
    /// announced, and the notice still names the first keeper (<see cref="JellyboostPruneNotice.ResolvedAt"/>,
    /// <see cref="JellyboostPruneNotice.ResolvedByYou"/>).
    /// </summary>
    public bool AlreadyKept { get; set; }

    /// <summary>Gets or sets the notices announced to free the same space, each with a full countdown.</summary>
    public JellyboostPruneNotice[] Replacements { get; set; } = [];
}

/// <summary>A title the pruning looked at.</summary>
public class JellyboostPruneUnit
{
    /// <summary>Gets or sets <c>movie</c> or <c>season</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the movie or season.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the series of a season.</summary>
    public Guid? SeriesId { get; set; }

    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the size in bytes.</summary>
    public long Bytes { get; set; }

    /// <summary>Gets or sets when it was added (UTC).</summary>
    public DateTime AddedAt { get; set; }

    /// <summary>Gets or sets the latest real play by anyone (UTC).</summary>
    public DateTime? LastPlayedAt { get; set; }

    /// <summary>Gets or sets sts, lts or mixed.</summary>
    public string Tier { get; set; } = string.Empty;

    /// <summary>Gets or sets why it is left alone; null for a candidate.</summary>
    public string? Reason { get; set; }

    /// <summary>Gets or sets more on the reason.</summary>
    public string? Detail { get; set; }
}

/// <summary>Space of STS and LTS together.</summary>
public class JellyboostPruneSpace
{
    /// <summary>Gets or sets a value indicating whether every volume could be read.</summary>
    public bool Known { get; set; }

    /// <summary>Gets or sets the total size in bytes.</summary>
    public long TotalBytes { get; set; }

    /// <summary>Gets or sets the free bytes.</summary>
    public long FreeBytes { get; set; }

    /// <summary>Gets or sets the free space in percent.</summary>
    public double FreePercent { get; set; }
}

/// <summary>The dry run.</summary>
public class JellyboostPrunePreview
{
    /// <summary>Gets or sets a value indicating whether pruning is switched on.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the percent under which titles start to be announced.</summary>
    public int LowPercent { get; set; }

    /// <summary>Gets or sets the percent the announced titles bring storage back to.</summary>
    public int TargetPercent { get; set; }

    /// <summary>Gets or sets the days of notice.</summary>
    public int NoticeDays { get; set; }

    /// <summary>Gets or sets the space of STS and LTS together.</summary>
    public JellyboostPruneSpace Space { get; set; } = new();

    /// <summary>Gets or sets the bytes the pending notices will free.</summary>
    public long PendingBytes { get; set; }

    /// <summary>Gets or sets the bytes of pruned LTS files waiting for their delete.</summary>
    public long QueuedDeleteBytes { get; set; }

    /// <summary>Gets or sets why a real run would do nothing right now (scan-running, library-unavailable, space-unknown).</summary>
    public string? Blocked { get; set; }

    /// <summary>Gets or sets a value indicating whether announcing is under way.</summary>
    public bool Active { get; set; }

    /// <summary>Gets or sets the bytes still to free after the titles below.</summary>
    public long ShortfallBytes { get; set; }

    /// <summary>Gets or sets a value indicating whether the nightly limits cut the list short.</summary>
    public bool CapReached { get; set; }

    /// <summary>Gets or sets the titles a run would announce now.</summary>
    public JellyboostPruneUnit[] WouldAnnounce { get; set; } = [];

    /// <summary>Gets or sets the candidates after those.</summary>
    public JellyboostPruneUnit[] NextInLine { get; set; } = [];

    /// <summary>Gets or sets the titles left alone, with why.</summary>
    public JellyboostPruneUnit[] Excluded { get; set; } = [];

    /// <summary>Gets or sets the notices now.</summary>
    public JellyboostPruneNotice[] Pending { get; set; } = [];
}

/// <summary>What a run did.</summary>
public class JellyboostPruneRunResult
{
    /// <summary>Gets or sets a value indicating whether pruning is switched on.</summary>
    public bool Ran { get; set; }

    /// <summary>Gets or sets why nothing was done.</summary>
    public string? Blocked { get; set; }

    /// <summary>Gets or sets the notices created.</summary>
    public int Announced { get; set; }

    /// <summary>Gets or sets the notices withdrawn.</summary>
    public int Withdrawn { get; set; }

    /// <summary>Gets or sets the titles deleted.</summary>
    public int Pruned { get; set; }

    /// <summary>Gets or sets the titles that could not be deleted yet.</summary>
    public int Postponed { get; set; }

    /// <summary>Gets or sets the titles held back by the nightly limits until an administrator confirms (<c>?confirm=true</c>).</summary>
    public int WaitingForConfirmation { get; set; }

    /// <summary>Gets or sets the bytes deleted.</summary>
    public long FreedBytes { get; set; }

    /// <summary>Gets or sets a value indicating whether the nightly limits cut the announcements short.</summary>
    public bool CapReached { get; set; }
}
