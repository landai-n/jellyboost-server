using System.Text.Json.Serialization;

namespace Jellyboost.Discover.Arr;

// Radarr / Sonarr API v3 resources: only the fields Discover reads.

public class RadarrMovie
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("tmdbId")] public int TmdbId { get; set; }
    [JsonPropertyName("monitored")] public bool Monitored { get; set; }
    [JsonPropertyName("hasFile")] public bool HasFile { get; set; }
    /// <summary>Released enough for Radarr's minimum availability.</summary>
    [JsonPropertyName("isAvailable")] public bool IsAvailable { get; set; }
    [JsonPropertyName("added")] public DateTime? Added { get; set; }
}

public class SonarrSeasonStatistics
{
    [JsonPropertyName("episodeFileCount")] public int EpisodeFileCount { get; set; }
    /// <summary>Monitored episodes that have aired, or that have a file.</summary>
    [JsonPropertyName("episodeCount")] public int EpisodeCount { get; set; }
    [JsonPropertyName("totalEpisodeCount")] public int TotalEpisodeCount { get; set; }
}

public class SonarrSeason
{
    [JsonPropertyName("seasonNumber")] public int SeasonNumber { get; set; }
    [JsonPropertyName("monitored")] public bool Monitored { get; set; }
    [JsonPropertyName("statistics")] public SonarrSeasonStatistics? Statistics { get; set; }
}

public class SonarrSeries
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("tvdbId")] public int TvdbId { get; set; }
    [JsonPropertyName("tmdbId")] public int TmdbId { get; set; }
    [JsonPropertyName("added")] public DateTime? Added { get; set; }
    [JsonPropertyName("seasons")] public List<SonarrSeason> Seasons { get; set; } = new();
}

public class ArrEpisode
{
    [JsonPropertyName("seasonNumber")] public int SeasonNumber { get; set; }
    [JsonPropertyName("episodeNumber")] public int EpisodeNumber { get; set; }
}

/// <summary>A queue entry. A season pack shows up once per episode, all with the same downloadId.</summary>
public class ArrQueueItem
{
    [JsonPropertyName("movieId")] public int? MovieId { get; set; }
    [JsonPropertyName("seriesId")] public int? SeriesId { get; set; }
    [JsonPropertyName("downloadId")] public string? DownloadId { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    /// <summary>downloading, paused, queued, completed, delay, warning, failed...</summary>
    [JsonPropertyName("status")] public string? Status { get; set; }
    /// <summary>ok, warning, error.</summary>
    [JsonPropertyName("trackedDownloadStatus")] public string? TrackedDownloadStatus { get; set; }
    [JsonPropertyName("size")] public double Size { get; set; }
    [JsonPropertyName("sizeleft")] public double SizeLeft { get; set; }
    [JsonPropertyName("estimatedCompletionTime")] public DateTime? EstimatedCompletionTime { get; set; }
    [JsonPropertyName("episode")] public ArrEpisode? Episode { get; set; }
}

public class ArrQueuePage
{
    [JsonPropertyName("totalRecords")] public int TotalRecords { get; set; }
    [JsonPropertyName("records")] public List<ArrQueueItem> Records { get; set; } = new();
}

/// <summary>A command Radarr/Sonarr ran recently or are running (GET /command).</summary>
public class ArrCommand
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    /// <summary>queued, started, completed, failed, aborted, cancelled...</summary>
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("body")] public ArrCommandBody? Body { get; set; }

    public bool Active => Status is "queued" or "started";
}

public class ArrCommandBody
{
    [JsonPropertyName("seriesId")] public int? SeriesId { get; set; }
    [JsonPropertyName("movieIds")] public List<int>? MovieIds { get; set; }
}

public class JellyboostDiscoverArrQualityProfile
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
}

public class ArrRootFolder
{
    [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
    [JsonPropertyName("accessible")] public bool Accessible { get; set; } = true;
}

public class ArrSystemStatus
{
    [JsonPropertyName("appName")] public string? AppName { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
}

/// <summary>Quality profiles and root folders, for the config page.</summary>
public class JellyboostDiscoverArrOptions
{
    [JsonPropertyName("profiles")] public List<JellyboostDiscoverArrQualityProfile> Profiles { get; set; } = new();
    [JsonPropertyName("rootFolders")] public List<string> RootFolders { get; set; } = new();
}

/// <summary>One season as Discover sees it in Sonarr.</summary>
public class ArrSeason
{
    public int SeasonNumber { get; set; }
    public bool Monitored { get; set; }
    public int Files { get; set; }
    /// <summary>Monitored episodes aired (or with a file): 0 means nothing to grab yet.</summary>
    public int Aired { get; set; }
    public int Total { get; set; }

    /// <summary>Every episode there, or every aired one of a monitored season.</summary>
    public bool Complete => (Total > 0 && Files >= Total) || (Monitored && Aired > 0 && Files >= Aired);
}

/// <summary>A title in Radarr or Sonarr, keyed like everything else ("movie:123").</summary>
public class ArrMedia
{
    public string MediaType { get; set; } = "movie";
    public int TmdbId { get; set; }
    /// <summary>Radarr movie id / Sonarr series id.</summary>
    public int ArrId { get; set; }
    public bool Monitored { get; set; }
    /// <summary>Movies: Radarr has the file.</summary>
    public bool HasFile { get; set; }
    /// <summary>Movies: released enough to be grabbed. Always true for series.</summary>
    public bool IsAvailable { get; set; } = true;
    public DateTime? Added { get; set; }
    /// <summary>Series, regular seasons only (no specials).</summary>
    public List<ArrSeason> Seasons { get; set; } = new();
    public List<ArrQueueItem> Queue { get; set; } = new();
    /// <summary>A search for this title is queued or running in Radarr/Sonarr right now.</summary>
    public bool Searching { get; set; }

    /// <summary>Seasons (or the movie) Radarr/Sonarr are told to fetch and do not have yet.</summary>
    public List<ArrSeason> Wanted => Seasons.Where(s => s.Monitored && !s.Complete).ToList();
}
