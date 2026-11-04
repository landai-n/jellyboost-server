namespace Jellyboost.Archive.Api;

/// <summary>Space of one volume.</summary>
public class JellyboostArchiveVolume
{
    /// <summary>Gets or sets the path the numbers were read for.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Gets or sets every path on this volume (library folders sharing one disk are one volume); <see cref="Path"/> is the first.</summary>
    public string[] Paths { get; set; } = [];

    /// <summary>Gets or sets the size of the volume in bytes.</summary>
    public long TotalBytes { get; set; }

    /// <summary>Gets or sets the free bytes.</summary>
    public long FreeBytes { get; set; }
}

/// <summary>One archive job.</summary>
public class JellyboostArchiveJob
{
    /// <summary>Gets or sets the job id.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the request id (jobs of one request share it).</summary>
    public Guid RequestId { get; set; }

    /// <summary>Gets or sets archive or restore.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the file id.</summary>
    public Guid FileId { get; set; }

    /// <summary>Gets or sets the library item.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets manual, policy, favorite, prefetch or playback.</summary>
    public string Origin { get; set; } = string.Empty;

    /// <summary>Gets or sets the priority (higher runs first).</summary>
    public int Priority { get; set; }

    /// <summary>Gets or sets queued, running, paused, done, cancelled or failed.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Gets or sets the bytes copied.</summary>
    public long BytesDone { get; set; }

    /// <summary>Gets or sets the bytes to copy.</summary>
    public long BytesTotal { get; set; }

    /// <summary>Gets or sets how many times it failed.</summary>
    public int Attempts { get; set; }

    /// <summary>Gets or sets the last error or deferral reason.</summary>
    public string? LastError { get; set; }

    /// <summary>Gets or sets why a queued job is held back without having failed: <c>lts-space</c> (the archive disk is full) or <c>sts-space</c> (the library disk is); null otherwise.</summary>
    public string? DeferReason { get; set; }

    /// <summary>Gets or sets a value indicating whether an admin must resolve a destination conflict.</summary>
    public bool Conflict { get; set; }

    /// <summary>Gets or sets the chosen resolution.</summary>
    public string? Resolution { get; set; }

    /// <summary>Gets or sets when it was created.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Gets or sets when it started.</summary>
    public DateTime? StartedAt { get; set; }

    /// <summary>Gets or sets when it ended.</summary>
    public DateTime? FinishedAt { get; set; }

    /// <summary>Gets or sets the earliest retry time.</summary>
    public DateTime? NextAttemptAt { get; set; }
}

/// <summary>A page of jobs.</summary>
public class JellyboostArchiveJobPage
{
    /// <summary>Gets or sets the jobs, newest first.</summary>
    public IReadOnlyList<JellyboostArchiveJob> Items { get; set; } = [];

    /// <summary>Gets or sets the number of jobs matching the filter.</summary>
    public int TotalRecordCount { get; set; }

    /// <summary>Gets or sets the index of the first job.</summary>
    public int StartIndex { get; set; }
}

/// <summary>State of the archive.</summary>
public class JellyboostArchiveStatus
{
    /// <summary>Gets or sets a value indicating whether archiving is configured.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the space of the volumes holding the libraries (STS).</summary>
    public IReadOnlyList<JellyboostArchiveVolume> Sts { get; set; } = [];

    /// <summary>Gets or sets the space of the archive volume.</summary>
    public JellyboostArchiveVolume? Lts { get; set; }

    /// <summary>Gets or sets the number of files per state (STS, ARCHIVING, LTS_DRAINING, LTS, RESTORING, STS_DRAINING).</summary>
    public Dictionary<string, int> FileStates { get; set; } = new();

    /// <summary>Gets or sets the number of jobs per state.</summary>
    public Dictionary<string, int> JobStates { get; set; } = new();

    /// <summary>Gets or sets the job being worked on, with its progress.</summary>
    public JellyboostArchiveJob? CurrentJob { get; set; }

    /// <summary>Gets or sets a value indicating whether the mover is held to the streaming rate because a reader is active.</summary>
    public bool Throttled { get; set; }

    /// <summary>Gets or sets a value indicating whether the archive disk counts as awake.</summary>
    public bool LtsAwake { get; set; }

    /// <summary>Gets or sets the deletes waiting for the archive disk to be awake.</summary>
    public int PendingLtsDeletes { get; set; }

    /// <summary>Gets or sets the number of files being read right now.</summary>
    public int ActiveReaders { get; set; }

    /// <summary>Gets or sets what an administrator should look at (for instance a new file next to an archived one).</summary>
    public IReadOnlyList<JellyboostArchiveWarning> Warnings { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether archive jobs are waiting for room on the archive disk and it still has less than they need.</summary>
    public bool LtsFull { get; set; }

    /// <summary>Gets or sets the archive jobs waiting for room on the archive disk; null when none wait.</summary>
    public JellyboostArchiveWaitingForSpace? WaitingForSpace { get; set; }
}

/// <summary>Archive jobs that wait because the archive disk has no room.</summary>
public class JellyboostArchiveWaitingForSpace
{
    /// <summary>Gets or sets the number of queued archive jobs deferred for space.</summary>
    public int Jobs { get; set; }

    /// <summary>Gets or sets the bytes those jobs need.</summary>
    public long BytesNeeded { get; set; }

    /// <summary>Gets or sets the bytes free on the archive disk beyond the safety margin; null when unknown.</summary>
    public long? FreeBytes { get; set; }
}

/// <summary>A condition of the archive that needs a human decision.</summary>
public class JellyboostArchiveWarning
{
    /// <summary>Gets or sets the short code, for instance <c>upgrade-while-archived</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the file (inventory id) the warning is about.</summary>
    public Guid FileId { get; set; }

    /// <summary>Gets or sets the path that caused it.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Gets or sets what happened and what was (not) done.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Gets or sets when it was first noticed (UTC).</summary>
    public DateTime At { get; set; }
}

/// <summary>What an archive or restore request did.</summary>
public class JellyboostArchiveRequestResult
{
    /// <summary>Gets or sets the requested item.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets archive or restore.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the number of media files the item expands to.</summary>
    public int Files { get; set; }

    /// <summary>Gets or sets the number of jobs created.</summary>
    public int Queued { get; set; }

    /// <summary>Gets or sets the number of files that already had a job (merged, priority kept at the highest).</summary>
    public int Merged { get; set; }

    /// <summary>Gets or sets the number of files that already are in the wanted tier.</summary>
    public int AlreadyDone { get; set; }

    /// <summary>Gets or sets the number of files whose running archive was cancelled by a restore.</summary>
    public int Cancelled { get; set; }

    /// <summary>Gets or sets the jobs responsible for the files.</summary>
    public IReadOnlyList<JellyboostArchiveJob> Jobs { get; set; } = [];
}

/// <summary>The tier of one media file.</summary>
public class JellyboostArchiveFileTier
{
    /// <summary>Gets or sets the file id.</summary>
    public Guid FileId { get; set; }

    /// <summary>Gets or sets the library item of the file.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets STS, ARCHIVING, LTS_DRAINING, LTS, RESTORING or STS_DRAINING.</summary>
    public string Tier { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the file is served from LTS now.</summary>
    public bool ServedFromLts { get; set; }

    /// <summary>Gets or sets the size in bytes (0 when never moved).</summary>
    public long Bytes { get; set; }

    /// <summary>Gets or sets the library path.</summary>
    public string? StsPath { get; set; }

    /// <summary>Gets or sets the archive path.</summary>
    public string? LtsPath { get; set; }

    /// <summary>Gets or sets when the file last moved.</summary>
    public DateTime? MovedAt { get; set; }

    /// <summary>Gets or sets when the file was last played or opened.</summary>
    public DateTime? LastAccess { get; set; }
}

/// <summary>The tiers of the files below an item.</summary>
public class JellyboostArchiveItemTier
{
    /// <summary>Gets or sets the item.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets a summary: STS, LTS, MIXED or MOVING.</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>Gets or sets the files.</summary>
    public IReadOnlyList<JellyboostArchiveFileTier> Files { get; set; } = [];
}

/// <summary>A movie or a season the automatic archiving policy looked at.</summary>
public class JellyboostArchivePolicyItem
{
    /// <summary>Gets or sets movie or season.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the movie or season id.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the series of a season.</summary>
    public Guid? SeriesId { get; set; }

    /// <summary>Gets or sets the title (a season: series name and season number).</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the number of media files that would move (0 for an excluded item).</summary>
    public int Files { get; set; }

    /// <summary>Gets or sets the size in bytes of the files that would move (0 for an excluded item).</summary>
    public long Bytes { get; set; }

    /// <summary>Gets or sets when it was added (a season: its newest episode).</summary>
    public DateTime AddedAt { get; set; }

    /// <summary>Gets or sets the latest play by anyone.</summary>
    public DateTime? LastPlayedAt { get; set; }

    /// <summary>Gets or sets the latest read from the archive or restore.</summary>
    public DateTime? LastAccessAt { get; set; }

    /// <summary>
    /// Gets or sets the reason. A candidate: never-played or idle. An excluded item: moving, job-active, favorite, favorite-season,
    /// favorite-series, in-progress, next-up, request, too-new, recently-played, recently-accessed, free-space-ok, free-space-unknown, lts-full (the archive disk has no room; the detail is the bytes needed and the bytes available, separated by a slash) or lts-space-unknown.
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Gets or sets more on the reason: days since the last activity, the requesting user.</summary>
    public string? Detail { get; set; }
}

/// <summary>The dry run of the automatic archiving policy.</summary>
public class JellyboostArchivePolicyPreview
{
    /// <summary>Gets or sets a value indicating whether the policy is on (a preview is available either way).</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the added-at limit in days.</summary>
    public int MinAgeDays { get; set; }

    /// <summary>Gets or sets the idle limit in days.</summary>
    public int UnplayedDays { get; set; }

    /// <summary>Gets or sets all or untilFree.</summary>
    public string Mode { get; set; } = string.Empty;

    /// <summary>Gets or sets the free space aimed for in untilFree mode.</summary>
    public int TargetFreePercent { get; set; }

    /// <summary>Gets or sets what a run would archive now.</summary>
    public IReadOnlyList<JellyboostArchivePolicyItem> Candidates { get; set; } = [];

    /// <summary>Gets or sets the total size in bytes of the candidates.</summary>
    public long TotalBytes { get; set; }

    /// <summary>Gets or sets what was left alone and why (when asked for; at most 1000 items).</summary>
    public IReadOnlyList<JellyboostArchivePolicyItem> Excluded { get; set; } = [];

    /// <summary>Gets or sets how many items were left alone.</summary>
    public int ExcludedCount { get; set; }

    /// <summary>Gets or sets how many items are already entirely on the archive.</summary>
    public int AlreadyArchived { get; set; }
}

/// <summary>What a policy run queued.</summary>
public class JellyboostArchivePolicyRunResult
{
    /// <summary>Gets or sets the number of movies and seasons archived.</summary>
    public int Items { get; set; }

    /// <summary>Gets or sets the number of jobs queued.</summary>
    public int JobsQueued { get; set; }

    /// <summary>Gets or sets the total size in bytes of the items.</summary>
    public long TotalBytes { get; set; }

    /// <summary>Gets or sets the items.</summary>
    public IReadOnlyList<JellyboostArchivePolicyItem> Candidates { get; set; } = [];
}
