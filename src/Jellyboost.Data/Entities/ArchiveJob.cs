using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// One persistent move of one media file between STS and LTS (a movie, season or series request is expanded to one job per
/// file). At most one active job exists per file: a second request for the same file is merged into it, keeping the highest
/// priority. The mover runs one job at a time, highest priority first.
/// </summary>
public class ArchiveJob
{
    /// <summary>Job kind: copy to LTS.</summary>
    public const string KindArchive = "archive";

    /// <summary>Job kind: copy back to STS.</summary>
    public const string KindRestore = "restore";

    /// <summary>Origin: an admin asked for it.</summary>
    public const string OriginManual = "manual";

    /// <summary>Origin: the nightly policy selected it.</summary>
    public const string OriginPolicy = "policy";

    /// <summary>Origin: a user favorited the item.</summary>
    public const string OriginFavorite = "favorite";

    /// <summary>Origin: season prefetch after playback of an archived episode.</summary>
    public const string OriginPrefetch = "prefetch";

    /// <summary>Origin: playback itself.</summary>
    public const string OriginPlayback = "playback";

    /// <summary>State: waiting for the mover.</summary>
    public const string Queued = "queued";

    /// <summary>State: the mover works on it.</summary>
    public const string Running = "running";

    /// <summary>State: held back (the file is being streamed); resumes by itself.</summary>
    public const string Paused = "paused";

    /// <summary>State: finished.</summary>
    public const string Done = "done";

    /// <summary>State: cancelled.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>State: gave up after the retries; needs an admin.</summary>
    public const string Failed = "failed";

    /// <summary>Priority of a favorite restore (highest).</summary>
    public const int PriorityFavorite = 400;

    /// <summary>Priority of a season prefetch.</summary>
    public const int PriorityPrefetch = 300;

    /// <summary>Priority of an admin request.</summary>
    public const int PriorityManual = 200;

    /// <summary>Priority of a policy archive (lowest).</summary>
    public const int PriorityPolicy = 100;

    /// <summary>Defer reason: the archive disk (LTS) has no room for the copy; retried later, not a failure.</summary>
    public const string DeferLtsSpace = "lts-space";

    /// <summary>Defer reason: the library disk (STS) has no room for the restore; retried later, not a failure.</summary>
    public const string DeferStsSpace = "sts-space";

    /// <summary>Gets the priority of an origin.</summary>
    /// <param name="origin">The origin.</param>
    /// <returns>The priority.</returns>
    public static int PriorityOf(string origin) => origin switch
    {
        OriginFavorite => PriorityFavorite,
        OriginPlayback => PriorityFavorite,
        OriginPrefetch => PriorityPrefetch,
        OriginManual => PriorityManual,
        _ => PriorityPolicy,
    };

    /// <summary>Gets a value indicating whether a state still has work to do.</summary>
    /// <param name="state">The state.</param>
    /// <returns>True for queued, running and paused.</returns>
    public static bool IsActive(string state) => state is Queued or Running or Paused;

    /// <summary>Gets or sets the job id.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the request this job was expanded from (one id per API call or trigger).</summary>
    public Guid RequestId { get; set; }

    /// <summary>Gets or sets the kind, <see cref="KindArchive"/> or <see cref="KindRestore"/>.</summary>
    public string Kind { get; set; } = KindArchive;

    /// <summary>Gets or sets the file (<c>StorageTier.FileId</c>; for a file never moved, the id of its primary item).</summary>
    public Guid FileId { get; set; }

    /// <summary>Gets or sets the library item of the file, for display.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the display title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the season (or the movie for a movie and its alternate versions) the job belongs to; a policy job cancelled by playback takes the rest of its group with it.</summary>
    public Guid? GroupId { get; set; }

    /// <summary>Gets or sets the play order within the group; ties of equal priority run in this order.</summary>
    public int SortOrder { get; set; }

    /// <summary>Gets or sets the origin.</summary>
    public string Origin { get; set; } = OriginManual;

    /// <summary>Gets or sets the priority (higher runs first).</summary>
    public int Priority { get; set; }

    /// <summary>Gets or sets the state.</summary>
    public string State { get; set; } = Queued;

    /// <summary>Gets or sets the size of the file in bytes (0 until known).</summary>
    public long BytesTotal { get; set; }

    /// <summary>Gets or sets the bytes copied so far.</summary>
    public long BytesDone { get; set; }

    /// <summary>Gets or sets how many times the job failed and was retried.</summary>
    public int Attempts { get; set; }

    /// <summary>Gets or sets the earliest time the job may run again (retry back-off, deferral).</summary>
    public DateTime? NextAttemptAt { get; set; }

    /// <summary>Gets or sets the last error or deferral reason.</summary>
    public string? LastError { get; set; }

    /// <summary>Gets or sets why a queued job is held back without having failed (<see cref="DeferLtsSpace"/>, <see cref="DeferStsSpace"/>); null otherwise. Cleared when the job runs again.</summary>
    public string? DeferReason { get; set; }

    /// <summary>Gets or sets a value indicating whether the job failed on a destination conflict an admin must resolve.</summary>
    public bool Conflict { get; set; }

    /// <summary>Gets or sets how an admin resolved a conflict, <c>keep-source</c> or <c>keep-destination</c>.</summary>
    public string? Resolution { get; set; }

    /// <summary>Gets or sets who asked for it, if a user did.</summary>
    public Guid? UserId { get; set; }

    /// <summary>Gets or sets when the job was created (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Gets or sets when the job last started (UTC).</summary>
    public DateTime? StartedAt { get; set; }

    /// <summary>Gets or sets when the job finished, failed or was cancelled (UTC).</summary>
    public DateTime? FinishedAt { get; set; }

    /// <summary>Gets or sets when the row last changed (UTC).</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>Gets a copy of the job.</summary>
    /// <returns>The copy.</returns>
    public ArchiveJob Clone() => (ArchiveJob)MemberwiseClone();
}
