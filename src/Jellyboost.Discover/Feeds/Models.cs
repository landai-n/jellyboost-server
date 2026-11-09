using System.Text.Json.Serialization;

namespace Jellyboost.Discover.Feeds;

public static class ItemStatus
{
    public const string Available = "available";
    public const string Partial = "partial";
    public const string Requested = "requested";
    public const string Missing = "missing";
}

/// <summary>One title as sent to the web UI.</summary>
public class JellyboostDiscoverItem
{
    [JsonPropertyName("tmdbId")] public int TmdbId { get; set; }
    [JsonPropertyName("mediaType")] public string MediaType { get; set; } = "movie";
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("year")] public int? Year { get; set; }
    [JsonPropertyName("posterPath")] public string? PosterPath { get; set; }
    [JsonPropertyName("backdropPath")] public string? BackdropPath { get; set; }
    [JsonPropertyName("overview")] public string? Overview { get; set; }
    [JsonPropertyName("voteAverage")] public double? VoteAverage { get; set; }
    [JsonPropertyName("popularity")] public double Popularity { get; set; }
    /// <summary>Top 10 rank, 1-based.</summary>
    [JsonPropertyName("rank")] public int? Rank { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = ItemStatus.Missing;
    /// <summary>Jellyfin item id when the title is in the library.</summary>
    [JsonPropertyName("jellyfinId")] public string? JellyfinId { get; set; }
    /// <summary>
    /// Tag of the Primary image the library shows this user (<c>/Items/{jellyfinId}/Images/Primary?tag=</c>), when the title is in
    /// the library; <see cref="PosterPath"/> is then only a fallback.
    /// </summary>
    [JsonPropertyName("posterImageTag")] public string? PosterImageTag { get; set; }
    /// <summary>Set while jellyboost-grab is downloading the title.</summary>
    [JsonPropertyName("download")] public JellyboostDiscoverDownloadInfo? Download { get; set; }
    /// <summary>Set on the "requested" list: where a request that is not downloading yet stands.</summary>
    [JsonPropertyName("request")] public JellyboostDiscoverRequestInfo? Request { get; set; }
    /// <summary>On recommendations: the watched title it is recommended for.</summary>
    [JsonPropertyName("because")] public string? Because { get; set; }
    /// <summary>On recommendations: <see cref="Because"/> is a favourite rather than just watched.</summary>
    [JsonPropertyName("becauseFavorite")] public bool BecauseFavorite { get; set; }

    public JellyboostDiscoverItem Clone() => (JellyboostDiscoverItem)MemberwiseClone();

    public static int? YearOf(string? date)
        => date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), out var y) ? y : null;
}

/// <summary>Progress of one download (a movie file, a season pack, an episode...).</summary>
public class JellyboostDiscoverDownloadEntry
{
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "queued";
    /// <summary>0..1</summary>
    [JsonPropertyName("progress")] public double Progress { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sizeLeft")] public long SizeLeft { get; set; }
    /// <summary>Estimated end (UTC), only while actually downloading.</summary>
    [JsonPropertyName("eta")] public DateTime? Eta { get; set; }
    [JsonPropertyName("seasons")] public List<int> Seasons { get; set; } = new();
    [JsonPropertyName("episodes")] public int Episodes { get; set; }
}

/// <summary>Every download of a title, summed up, plus the individual downloads.</summary>
public class JellyboostDiscoverDownloadInfo : JellyboostDiscoverDownloadEntry
{
    [JsonPropertyName("entries")] public List<JellyboostDiscoverDownloadEntry> Entries { get; set; } = new();
}

public static class RequestState
{
    public const string Unreleased = "unreleased"; // wanted, but not out yet
    public const string Searching = "searching";   // requested recently, nothing in the queue yet
    public const string NotFound = "notFound";     // requested a while ago, still nothing grabbed
}

/// <summary>A wanted title that is not downloading (yet).</summary>
public class JellyboostDiscoverRequestInfo
{
    [JsonPropertyName("state")] public string State { get; set; } = RequestState.Searching;
    [JsonPropertyName("requestedAt")] public DateTime? RequestedAt { get; set; }
    [JsonPropertyName("requestedBy")] public string? RequestedBy { get; set; }
    [JsonPropertyName("seasons")] public List<int> Seasons { get; set; } = new();
}

/// <summary>What the UI polls: current downloads, and the status of every title that is not missing.</summary>
public class JellyboostDiscoverLiveInfo
{
    [JsonPropertyName("downloads")] public List<JellyboostDiscoverItem> Downloads { get; set; } = new();
    /// <summary>Requested titles that are neither downloading nor available, newest request first.</summary>
    [JsonPropertyName("requests")] public List<JellyboostDiscoverItem> Requests { get; set; } = new();
    /// <summary>"available" / "partial" / "requested" -> keys ("movie:123"); absent titles are missing.</summary>
    [JsonPropertyName("statuses")] public Dictionary<string, List<string>> Statuses { get; set; } = new();
}

public class JellyboostDiscoverRowInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
    [JsonPropertyName("providerId")] public int ProviderId { get; set; }
    [JsonPropertyName("providerName")] public string ProviderName { get; set; } = string.Empty;
    [JsonPropertyName("mediaType")] public string MediaType { get; set; } = "all";
}

public class JellyboostDiscoverServiceInfo
{
    [JsonPropertyName("providerId")] public int ProviderId { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("logoPath")] public string? LogoPath { get; set; }
}

public class JellyboostDiscoverHomeInfo
{
    [JsonPropertyName("show")] public bool Show { get; set; }
    /// <summary>-1 = after every home section, N = after section N.</summary>
    [JsonPropertyName("position")] public int Position { get; set; } = -1;
    /// <summary>Show the "Recommended for you" row (titles in the library) on the home page.</summary>
    [JsonPropertyName("recommendations")] public bool Recommendations { get; set; }
}

public class JellyboostDiscoverGenreInfo
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
}

public class JellyboostDiscoverRowPage
{
    [JsonPropertyName("items")] public List<JellyboostDiscoverItem> Items { get; set; } = new();
    [JsonPropertyName("page")] public int Page { get; set; } = 1;
    [JsonPropertyName("totalPages")] public int TotalPages { get; set; } = 1;
    /// <summary>Extra context, e.g. the Top 10 week ("2026-10-18").</summary>
    [JsonPropertyName("week")] public string? Week { get; set; }
}

public class JellyboostDiscoverRowsResponse
{
    [JsonPropertyName("rows")] public List<JellyboostDiscoverRowInfo> Rows { get; set; } = new();
    [JsonPropertyName("services")] public List<JellyboostDiscoverServiceInfo> Services { get; set; } = new();
    [JsonPropertyName("home")] public JellyboostDiscoverHomeInfo Home { get; set; } = new();
    [JsonPropertyName("canRequest")] public bool CanRequest { get; set; }
    /// <summary>Show the "Recommended for you" row (titles not in the library) in Discover.</summary>
    [JsonPropertyName("recommendations")] public bool Recommendations { get; set; }
    [JsonPropertyName("region")] public string Region { get; set; } = "FR";
}

public class JellyboostDiscoverSeasonInfo
{
    [JsonPropertyName("seasonNumber")] public int SeasonNumber { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("episodeCount")] public int EpisodeCount { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = ItemStatus.Missing;
}

/// <summary>The trailer a Discover card previews.</summary>
public class JellyboostDiscoverTrailerResponse
{
    /// <summary>YouTube video id, null when the title has no trailer.</summary>
    [JsonPropertyName("youTubeId")] public string? YouTubeId { get; set; }
}

public class JellyboostDiscoverDetailsResponse
{
    [JsonPropertyName("item")] public JellyboostDiscoverItem Item { get; set; } = new();
    [JsonPropertyName("tagline")] public string? Tagline { get; set; }
    [JsonPropertyName("genres")] public List<string> Genres { get; set; } = new();
    [JsonPropertyName("runtime")] public int? Runtime { get; set; }
    [JsonPropertyName("providers")] public List<string> Providers { get; set; } = new();
    [JsonPropertyName("seasons")] public List<JellyboostDiscoverSeasonInfo> Seasons { get; set; } = new();
}
