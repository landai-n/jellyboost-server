using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyboost.Archive.Grab;

/// <summary>A (season, episode) number pair.</summary>
/// <param name="Season">Season number (0 = specials).</param>
/// <param name="Episode">Episode number.</param>
public readonly record struct GrabEpisodeRef(int Season, int Episode);

/// <summary>What to snapshot: one movie, or the episode files of one series. Paths are STS paths as Jellyfin sees them.</summary>
public sealed record GrabTarget
{
    /// <summary>Gets movie or series.</summary>
    public string Kind { get; init; } = "movie";

    /// <summary>Gets the Jellyfin-namespace file paths (STS, before the move).</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary>Gets the TMDB id of the movie or series.</summary>
    public int? TmdbId { get; init; }

    /// <summary>Gets additional episodes by number (series).</summary>
    public IReadOnlyList<GrabEpisodeRef> Episodes { get; init; } = [];

    /// <summary>Creates a movie target.</summary>
    /// <param name="path">The movie file (Jellyfin path).</param>
    /// <param name="tmdbId">Optional TMDB id.</param>
    /// <returns>The target.</returns>
    public static GrabTarget Movie(string path, int? tmdbId = null)
        => new() { Kind = "movie", Paths = [path], TmdbId = tmdbId };

    /// <summary>Creates a target for episode files of one series.</summary>
    /// <param name="paths">The episode files (Jellyfin paths).</param>
    /// <param name="tmdbId">Optional TMDB id of the series.</param>
    /// <param name="episodes">Optional extra SxxEyy references.</param>
    /// <returns>The target.</returns>
    public static GrabTarget EpisodeFiles(IEnumerable<string> paths, int? tmdbId = null, IEnumerable<GrabEpisodeRef>? episodes = null)
        => new() { Kind = "series", Paths = paths.ToList(), TmdbId = tmdbId, Episodes = episodes?.ToList() ?? [] };
}

/// <summary>What to look a movie or series up by. Paths are STS paths as Jellyfin sees them.</summary>
/// <param name="Kind">movie or series.</param>
/// <param name="TmdbId">TMDB id.</param>
/// <param name="Path">A file of the title (Jellyfin path, never LTS), used when no TMDB id matches.</param>
public sealed record GrabTitleQuery(string Kind, int? TmdbId, string? Path);

/// <summary>A movie or series as jellyboost-grab knows it.</summary>
/// <param name="Id">The title id in jellyboost-grab.</param>
/// <param name="Kind">movie or series.</param>
/// <param name="Name">Title.</param>
/// <param name="OriginalLanguage">Original language as a tier language key (swedish); null when the service does not say.</param>
public sealed record GrabTitleInfo(int Id, string Kind, string? Name, string? OriginalLanguage);

/// <summary>Why a snapshot or an operation was skipped. The archive proceeds; the mover retries later.</summary>
public enum GrabSkipReason
{
    /// <summary>jellyboost-grab URL or token not set.</summary>
    Unconfigured,

    /// <summary>jellyboost-grab could not be reached (down, timeout).</summary>
    Unreachable,

    /// <summary>jellyboost-grab answered with an error status.</summary>
    HttpError,

    /// <summary>jellyboost-grab knows no such title or file.</summary>
    NotInGrab,

    /// <summary>The paths resolve to more than one title.</summary>
    Ambiguous,

    /// <summary>The snapshot was itself skipped, so there is nothing to apply.</summary>
    NoSnapshot,
}

/// <summary>Outcome of an unmonitor/restore call.</summary>
public enum GrabOutcome
{
    /// <summary>Applied (or already in the wanted state).</summary>
    Done,

    /// <summary>Not applied because jellyboost-grab is unconfigured/unreachable/does not know the item; retry later.</summary>
    Skipped,
}

/// <summary>Result of <see cref="IGrabArchiveClient.UnmonitorAsync"/>, <see cref="IGrabArchiveClient.PruneAsync"/> and <see cref="IGrabArchiveClient.RestoreAsync"/>.</summary>
/// <param name="Outcome">Done or Skipped.</param>
/// <param name="Reason">Why skipped.</param>
/// <param name="Message">Detail.</param>
/// <param name="Rescanned">A rescan was asked for (restore).</param>
/// <param name="Verified">True/false when the re-import was verified; null when not waited for or not verifiable.</param>
/// <param name="Problems">Verification findings (missing episodes, no file...).</param>
/// <param name="Snapshot">The snapshot to persist (Unmonitored flag updated).</param>
public sealed record GrabOperationResult(
    GrabOutcome Outcome,
    GrabSkipReason? Reason,
    string? Message,
    bool Rescanned,
    bool? Verified,
    IReadOnlyList<string> Problems,
    GrabSnapshot Snapshot);

/// <summary>jellyboost-grab could not be used (unconfigured, unreachable, error). Thrown by <see cref="IGrabArchiveClient.FindTitleAsync"/> only.</summary>
public sealed class GrabUnavailableException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="GrabUnavailableException"/> class.</summary>
    /// <param name="reason">Reason code.</param>
    /// <param name="message">Message.</param>
    public GrabUnavailableException(GrabSkipReason reason, string message)
        : base(message)
    {
        Reason = reason;
    }

    /// <summary>Gets the reason.</summary>
    public GrabSkipReason Reason { get; }
}

/// <summary>A file record of jellyboost-grab.</summary>
/// <param name="FileId">File id.</param>
/// <param name="Path">Jellyfin path of the file.</param>
/// <param name="Tier">Measured tier.</param>
/// <param name="TierLabel">Label of the tier.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="SceneName">Release name.</param>
public sealed record GrabFileInfo(int FileId, string? Path, int? Tier, string? TierLabel, long? Size, string? SceneName);

/// <summary>Wanted state of one episode.</summary>
/// <param name="EpisodeId">Episode id in jellyboost-grab.</param>
/// <param name="Season">Season number.</param>
/// <param name="Episode">Episode number.</param>
/// <param name="Wanted">Wanted before archiving.</param>
/// <param name="FileId">File id, when it had a file.</param>
public sealed record GrabEpisodeSnapshot(int EpisodeId, int Season, int Episode, bool Wanted, int? FileId);

/// <summary>State of the archived title: the movie, or the archived episodes of a series. The series' own flag is recorded but never changed.</summary>
/// <param name="TitleId">Title id in jellyboost-grab.</param>
/// <param name="Kind">movie or series.</param>
/// <param name="TmdbId">TMDB id.</param>
/// <param name="Name">Title.</param>
/// <param name="TitleWanted">The title's wanted flag before archiving (informational for a series).</param>
/// <param name="Episodes">The archived episodes (all episodes of each archived file); empty for a movie.</param>
/// <param name="Files">The file records (one per file; a multi-episode file is referenced by several episodes).</param>
public sealed record GrabTitleSnapshot(
    int TitleId,
    string Kind,
    int? TmdbId,
    string? Name,
    bool TitleWanted,
    IReadOnlyList<GrabEpisodeSnapshot> Episodes,
    IReadOnlyList<GrabFileInfo> Files);

/// <summary>The measurement of one file (Jellyfin path) as returned by <c>POST /lookup</c>.</summary>
/// <param name="Path">Jellyfin path the lookup was made with.</param>
/// <param name="Tier">Measured tier (1 is best).</param>
/// <param name="TierLabel">Label of the measured tier.</param>
/// <param name="TitleId">Title id in jellyboost-grab.</param>
/// <param name="EpisodeId">Episode id.</param>
/// <param name="FileId">File id.</param>
/// <param name="Raw">Full item, for display.</param>
public sealed record GrabTier(string Path, int? Tier, string? TierLabel, int? TitleId, int? EpisodeId, int? FileId, JsonElement? Raw);

/// <summary>
/// Persisted in <c>StorageTier.ArrSnapshot</c> (nullable JSON text; the column keeps its old name). Version 1 was the
/// Radarr/Sonarr snapshot; those are not read any more (see <see cref="GrabSnapshotJson.Deserialize"/>).
/// </summary>
public sealed record GrabSnapshot
{
    /// <summary>Current schema version.</summary>
    public const int CurrentVersion = 2;

    /// <summary>Gets the schema version.</summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Gets a value indicating whether the snapshot was captured (false = skipped, see <see cref="SkipReason"/>).</summary>
    public bool Captured { get; init; }

    /// <summary>Gets the reason when skipped.</summary>
    public GrabSkipReason? SkipReason { get; init; }

    /// <summary>Gets the human readable detail when skipped.</summary>
    public string? SkipMessage { get; init; }

    /// <summary>Gets the capture time (UTC).</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets the target; kept on skipped snapshots so the mover can re-run <c>SnapshotAsync(snapshot.Target)</c>.</summary>
    public GrabTarget? Target { get; init; }

    /// <summary>Gets the title state.</summary>
    public GrabTitleSnapshot? Title { get; init; }

    /// <summary>Gets the measurements of the files; empty when the service did not report them.</summary>
    public IReadOnlyList<GrabTier> Tiers { get; init; } = [];

    /// <summary>Gets why no tier was recorded (null when included).</summary>
    public string? TierSkipMessage { get; init; }

    /// <summary>Gets a value indicating whether jellyboost-grab was told to stop wanting the files (set by the caller of UnmonitorAsync).</summary>
    public bool Unmonitored { get; init; }
}

/// <summary>JSON (de)serialization of <see cref="GrabSnapshot"/> for the <c>ArrSnapshot</c> column.</summary>
public static class GrabSnapshotJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Serializes a snapshot.</summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <returns>JSON text.</returns>
    public static string Serialize(GrabSnapshot snapshot) => JsonSerializer.Serialize(snapshot, Options);

    /// <summary>
    /// Parses a column value; returns null for null, empty, unreadable or older text (never throws). A version 1 snapshot, taken
    /// when Radarr and Sonarr were in use, holds their ids and means nothing to jellyboost-grab: the title is looked up again
    /// when it is next needed.
    /// </summary>
    /// <param name="json">Column value.</param>
    /// <returns>The snapshot or null.</returns>
    public static GrabSnapshot? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var snapshot = JsonSerializer.Deserialize<GrabSnapshot>(json, Options);
            return snapshot is { Version: >= GrabSnapshot.CurrentVersion } ? snapshot : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
