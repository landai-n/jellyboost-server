namespace Jellyboost.Archive.Api;

/// <summary>Space of one volume.</summary>
public class JellyboostArchiveVolume
{
    /// <summary>Gets or sets the path the numbers were read for.</summary>
    public string Path { get; set; } = string.Empty;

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

/// <summary>State of the Archiverr migration: the run in progress, if any, and the report of the last finished one.</summary>
public class JellyboostArchiverrMigrationStatus
{
    /// <summary>Gets or sets a value indicating whether a run is in progress.</summary>
    public bool Running { get; set; }

    /// <summary>Gets or sets a value indicating whether the run in progress (or the last started) is a dry run.</summary>
    public bool DryRun { get; set; }

    /// <summary>Gets or sets when the run in progress started.</summary>
    public DateTime? StartedAt { get; set; }

    /// <summary>Gets or sets the step of the run in progress: reading, listing, migrating, probing or cleaning.</summary>
    public string? Phase { get; set; }

    /// <summary>Gets or sets how many units of the step are done, when it counts them.</summary>
    public int? Done { get; set; }

    /// <summary>Gets or sets how many units the step has, when it counts them.</summary>
    public int? Total { get; set; }

    /// <summary>Gets or sets the report of the most recent finished run (kept until the server restarts).</summary>
    public Migration.ArchiverrMigrationReport? LastReport { get; set; }

    /// <summary>Gets or sets the message of the exception that ended the last background run, if it threw.</summary>
    public string? LastError { get; set; }
}
