using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyboost.Archive.Arr;

/// <summary>Which *arr application.</summary>
public enum ArrServiceKind
{
    /// <summary>Radarr (movies).</summary>
    Radarr,

    /// <summary>Sonarr (series).</summary>
    Sonarr,
}

/// <summary>Connection settings of Radarr or Sonarr. The archive never reads Discover's configuration itself.</summary>
/// <param name="Url">Base URL, e.g. http://localhost:8989.</param>
/// <param name="ApiKey">X-Api-Key.</param>
public sealed record ArrConnection(string? Url, string? ApiKey)
{
    /// <summary>Gets a value indicating whether both URL and key are set.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>Connection settings of arr-releases (bearer token).</summary>
/// <param name="Url">Base URL.</param>
/// <param name="Token">Bearer token.</param>
public sealed record ArrReleasesConnection(string? Url, string? Token)
{
    /// <summary>Gets a value indicating whether the URL is set (the token may be empty on a trusted network).</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Url);
}

/// <summary>Supplies connection settings at call time, so settings changes apply without a restart.</summary>
public interface IArrConnectionProvider
{
    /// <summary>Gets the connection of Radarr or Sonarr (possibly unconfigured).</summary>
    /// <param name="kind">The service.</param>
    /// <returns>The connection.</returns>
    ArrConnection GetConnection(ArrServiceKind kind);

    /// <summary>Gets the arr-releases connection, or null when it is not configured.</summary>
    /// <returns>The connection or null.</returns>
    ArrReleasesConnection? GetReleasesConnection();
}

/// <summary>An <see cref="IArrConnectionProvider"/> over delegates (adapters for Discover's settings live in the host).</summary>
public sealed class DelegateArrConnectionProvider : IArrConnectionProvider
{
    private readonly Func<ArrServiceKind, ArrConnection> _arr;
    private readonly Func<ArrReleasesConnection?> _releases;

    /// <summary>Initializes a new instance of the <see cref="DelegateArrConnectionProvider"/> class.</summary>
    /// <param name="arr">Connection by service.</param>
    /// <param name="releases">arr-releases connection or null.</param>
    public DelegateArrConnectionProvider(Func<ArrServiceKind, ArrConnection> arr, Func<ArrReleasesConnection?>? releases = null)
    {
        _arr = arr;
        _releases = releases ?? (() => null);
    }

    /// <inheritdoc />
    public ArrConnection GetConnection(ArrServiceKind kind) => _arr(kind);

    /// <inheritdoc />
    public ArrReleasesConnection? GetReleasesConnection() => _releases();
}

/// <summary>A (season, episode) number pair.</summary>
/// <param name="Season">Season number (0 = specials).</param>
/// <param name="Episode">Episode number.</param>
public readonly record struct ArrEpisodeRef(int Season, int Episode);

/// <summary>What to snapshot: one movie, or the episode files of one series. Paths are STS paths as Jellyfin sees them.</summary>
public sealed record ArrTarget
{
    /// <summary>Gets the service.</summary>
    public ArrServiceKind Service { get; init; }

    /// <summary>Gets the Jellyfin-namespace file paths (STS, before the move).</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary>Gets the TMDB id (movies).</summary>
    public int? TmdbId { get; init; }

    /// <summary>Gets the IMDb id (movies; used when no TMDB id is known).</summary>
    public string? ImdbId { get; init; }

    /// <summary>Gets the TVDB id (series).</summary>
    public int? TvdbId { get; init; }

    /// <summary>Gets additional episodes by number (series), resolved with <see cref="TvdbId"/> or the path's series.</summary>
    public IReadOnlyList<ArrEpisodeRef> Episodes { get; init; } = [];

    /// <summary>Creates a movie target.</summary>
    /// <param name="path">The movie file (Jellyfin path).</param>
    /// <param name="tmdbId">Optional TMDB id.</param>
    /// <param name="imdbId">Optional IMDb id.</param>
    /// <returns>The target.</returns>
    public static ArrTarget Movie(string path, int? tmdbId = null, string? imdbId = null)
        => new() { Service = ArrServiceKind.Radarr, Paths = [path], TmdbId = tmdbId, ImdbId = imdbId };

    /// <summary>Creates a target for episode files of one series.</summary>
    /// <param name="paths">The episode files (Jellyfin paths).</param>
    /// <param name="tvdbId">Optional TVDB id.</param>
    /// <param name="episodes">Optional extra SxxEyy references.</param>
    /// <returns>The target.</returns>
    public static ArrTarget EpisodeFiles(IEnumerable<string> paths, int? tvdbId = null, IEnumerable<ArrEpisodeRef>? episodes = null)
        => new() { Service = ArrServiceKind.Sonarr, Paths = paths.ToList(), TvdbId = tvdbId, Episodes = episodes?.ToList() ?? [] };
}

/// <summary>What to look a movie or series up by in the arr. Paths are STS paths as Jellyfin sees them.</summary>
/// <param name="Service">Radarr (movie) or Sonarr (series).</param>
/// <param name="TmdbId">TMDB id (movies).</param>
/// <param name="ImdbId">IMDb id (movies).</param>
/// <param name="TvdbId">TVDB id (series).</param>
/// <param name="Path">A file of the title (Jellyfin path, never LTS), used when no provider id matches.</param>
public sealed record ArrTitleQuery(ArrServiceKind Service, int? TmdbId, string? ImdbId, int? TvdbId, string? Path);

/// <summary>A movie or series as the arr knows it.</summary>
/// <param name="Service">Radarr or Sonarr.</param>
/// <param name="Id">Movie or series id in the arr.</param>
/// <param name="Title">Title.</param>
/// <param name="OriginalLanguage">Original language name as the arr spells it (for example French); null when the arr does not say.</param>
public sealed record ArrTitleInfo(ArrServiceKind Service, int Id, string? Title, string? OriginalLanguage);

/// <summary>Why a snapshot or an operation was skipped. The archive proceeds; the mover retries later.</summary>
public enum ArrSkipReason
{
    /// <summary>Radarr/Sonarr URL or key not set.</summary>
    Unconfigured,

    /// <summary>The arr could not be reached (down, timeout).</summary>
    Unreachable,

    /// <summary>The arr answered with an error status.</summary>
    HttpError,

    /// <summary>No matching movie/series/file in the arr.</summary>
    NotInArr,

    /// <summary>No path mapping covers the file.</summary>
    PathNotMapped,

    /// <summary>The paths resolve to more than one series or movie.</summary>
    Ambiguous,

    /// <summary>The snapshot was itself skipped, so there is nothing to apply.</summary>
    NoSnapshot,
}

/// <summary>Quality information of one arr file record.</summary>
/// <param name="FileId">episodefile or moviefile id.</param>
/// <param name="RelativePath">Path relative to the series/movie folder.</param>
/// <param name="Quality">Quality name, e.g. Bluray-1080p.</param>
/// <param name="CustomFormats">Custom format names.</param>
/// <param name="CustomFormatScore">Custom format score.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="SceneName">Scene name.</param>
public sealed record ArrFileInfo(
    int FileId,
    string? RelativePath,
    string? Quality,
    IReadOnlyList<string> CustomFormats,
    int? CustomFormatScore,
    long? Size,
    string? SceneName);

/// <summary>Radarr state of the movie.</summary>
/// <param name="MovieId">Radarr movie id.</param>
/// <param name="TmdbId">TMDB id.</param>
/// <param name="ImdbId">IMDb id.</param>
/// <param name="Title">Title.</param>
/// <param name="Monitored">Monitored before archiving.</param>
/// <param name="QualityProfileId">Quality profile id.</param>
/// <param name="ArrPath">Movie folder as Radarr sees it.</param>
/// <param name="File">Movie file record.</param>
public sealed record ArrMovieSnapshot(
    int MovieId,
    int? TmdbId,
    string? ImdbId,
    string? Title,
    bool Monitored,
    int? QualityProfileId,
    string? ArrPath,
    ArrFileInfo? File);

/// <summary>Monitored state of one episode.</summary>
/// <param name="EpisodeId">Sonarr episode id.</param>
/// <param name="Season">Season number.</param>
/// <param name="Episode">Episode number.</param>
/// <param name="Monitored">Monitored before archiving.</param>
/// <param name="EpisodeFileId">episodefile id, when it had a file.</param>
public sealed record ArrEpisodeSnapshot(int EpisodeId, int Season, int Episode, bool Monitored, int? EpisodeFileId);

/// <summary>Sonarr state of the archived episodes. The series' own monitored flag is recorded but never changed.</summary>
/// <param name="SeriesId">Sonarr series id.</param>
/// <param name="TvdbId">TVDB id.</param>
/// <param name="Title">Title.</param>
/// <param name="ArrPath">Series folder as Sonarr sees it.</param>
/// <param name="SeriesMonitored">Series monitored flag (informational).</param>
/// <param name="Episodes">The archived episodes (all episodes of each archived file).</param>
/// <param name="Files">File records (one per file; a multi-episode file is referenced by several episodes).</param>
public sealed record ArrSeriesSnapshot(
    int SeriesId,
    int? TvdbId,
    string? Title,
    string? ArrPath,
    bool SeriesMonitored,
    IReadOnlyList<ArrEpisodeSnapshot> Episodes,
    IReadOnlyList<ArrFileInfo> Files);

/// <summary>The arr-releases measurement of one file (Jellyfin path), as returned by POST /lookup.</summary>
/// <param name="Path">Jellyfin path the lookup was made with.</param>
/// <param name="Tier">Measured tier (raw, as arr-releases reports it).</param>
/// <param name="TierLabel">Label of the measured tier.</param>
/// <param name="EffectiveTier">Effective tier (dub aware).</param>
/// <param name="EffectiveLabel">Label of the effective tier.</param>
/// <param name="App">radarr or sonarr.</param>
/// <param name="ItemId">arr-releases item id.</param>
/// <param name="Raw">Full item view, for display.</param>
public sealed record ArrTier(
    string Path,
    string? Tier,
    string? TierLabel,
    string? EffectiveTier,
    string? EffectiveLabel,
    string? App,
    int? ItemId,
    JsonElement? Raw);

/// <summary>Persisted in <c>StorageTier.ArrSnapshot</c> (nullable JSON text).</summary>
public sealed record ArrSnapshot
{
    /// <summary>Current schema version.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Gets the schema version.</summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Gets a value indicating whether the snapshot was captured (false = skipped, see <see cref="SkipReason"/>).</summary>
    public bool Captured { get; init; }

    /// <summary>Gets the reason when skipped.</summary>
    public ArrSkipReason? SkipReason { get; init; }

    /// <summary>Gets the human readable detail when skipped.</summary>
    public string? SkipMessage { get; init; }

    /// <summary>Gets the capture time (UTC).</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets the target; kept on skipped snapshots so the mover can re-run <c>SnapshotAsync(snapshot.Target)</c>.</summary>
    public ArrTarget? Target { get; init; }

    /// <summary>Gets the movie state (Radarr).</summary>
    public ArrMovieSnapshot? Movie { get; init; }

    /// <summary>Gets the series state (Sonarr).</summary>
    public ArrSeriesSnapshot? Series { get; init; }

    /// <summary>Gets the arr-releases measurements; empty when arr-releases is not configured or failed.</summary>
    public IReadOnlyList<ArrTier> Tiers { get; init; } = [];

    /// <summary>Gets why no tier was recorded (null when included).</summary>
    public string? TierSkipMessage { get; init; }

    /// <summary>Gets a value indicating whether the arr was told to unmonitor (set by the client's UnmonitorAsync caller).</summary>
    public bool Unmonitored { get; init; }
}

/// <summary>JSON (de)serialization of <see cref="ArrSnapshot"/> for the <c>ArrSnapshot</c> column.</summary>
public static class ArrSnapshotJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Serializes a snapshot.</summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <returns>JSON text.</returns>
    public static string Serialize(ArrSnapshot snapshot) => JsonSerializer.Serialize(snapshot, Options);

    /// <summary>Parses a column value; returns null for null, empty or unreadable text (never throws).</summary>
    /// <param name="json">Column value.</param>
    /// <returns>The snapshot or null.</returns>
    public static ArrSnapshot? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ArrSnapshot>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
