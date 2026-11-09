using System.Text.Json.Serialization;
using Jellyboost.Abstractions;

namespace Jellyboost.Discover.Tmdb;

// Only the fields Discover uses; TMDB returns many more.

/// <summary>A movie or series in a TMDB list (discover, search).</summary>
public class TmdbResult
{
    [JsonPropertyName("id")] public int Id { get; set; }
    /// <summary>Only in multi search results: "movie", "tv" or "person".</summary>
    [JsonPropertyName("media_type")] public string? MediaType { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("original_title")] public string? OriginalTitle { get; set; }
    [JsonPropertyName("original_name")] public string? OriginalName { get; set; }
    [JsonPropertyName("release_date")] public string? ReleaseDate { get; set; }
    [JsonPropertyName("first_air_date")] public string? FirstAirDate { get; set; }
    [JsonPropertyName("poster_path")] public string? PosterPath { get; set; }
    [JsonPropertyName("backdrop_path")] public string? BackdropPath { get; set; }
    [JsonPropertyName("overview")] public string? Overview { get; set; }
    [JsonPropertyName("popularity")] public double Popularity { get; set; }
    [JsonPropertyName("vote_average")] public double VoteAverage { get; set; }

    [JsonIgnore] public string DisplayTitle => Title ?? Name ?? OriginalTitle ?? OriginalName ?? string.Empty;
    [JsonIgnore] public string? Date => string.IsNullOrEmpty(ReleaseDate) ? FirstAirDate : ReleaseDate;
}

/// <summary>The images of a title (<c>/{type}/{id}/images</c>); only the posters are read.</summary>
public class TmdbImages
{
    [JsonPropertyName("posters")] public List<TmdbImageInfo> Posters { get; set; } = new();
}

/// <summary>One image of a title, in TMDB's order.</summary>
public class TmdbImageInfo : IRankedImage
{
    [JsonPropertyName("file_path")] public string FilePath { get; set; } = string.Empty;
    [JsonPropertyName("iso_639_1")] public string? Language { get; set; }
    [JsonPropertyName("vote_average")] public double VoteAverage { get; set; }
    [JsonPropertyName("vote_count")] public int VoteCount { get; set; }
}

public class TmdbPage
{
    [JsonPropertyName("page")] public int Page { get; set; }
    [JsonPropertyName("total_pages")] public int TotalPages { get; set; }
    [JsonPropertyName("total_results")] public int TotalResults { get; set; }
    [JsonPropertyName("results")] public List<TmdbResult> Results { get; set; } = new();
}

public class TmdbGenre
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
}

public class TmdbGenreList
{
    [JsonPropertyName("genres")] public List<TmdbGenre> Genres { get; set; } = new();
}

public class TmdbProvider
{
    [JsonPropertyName("provider_id")] public int Id { get; set; }
    [JsonPropertyName("provider_name")] public string? Name { get; set; }
    [JsonPropertyName("logo_path")] public string? LogoPath { get; set; }
}

public class TmdbProviderList
{
    [JsonPropertyName("results")] public List<TmdbProvider> Results { get; set; } = new();
}

public class TmdbRegionProviders
{
    [JsonPropertyName("flatrate")] public List<TmdbProvider>? Flatrate { get; set; }
}

public class TmdbWatchProviders
{
    /// <summary>Keyed by ISO 3166-1 country ("FR").</summary>
    [JsonPropertyName("results")] public Dictionary<string, TmdbRegionProviders>? Results { get; set; }
}

public class TmdbSeason
{
    [JsonPropertyName("season_number")] public int SeasonNumber { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("episode_count")] public int EpisodeCount { get; set; }
    [JsonPropertyName("air_date")] public string? AirDate { get; set; }
}

public class TmdbExternalIds
{
    [JsonPropertyName("tvdb_id")] public int? TvdbId { get; set; }
}

/// <summary>/movie/{id} and /tv/{id} with watch/providers and external_ids appended, merged.</summary>
public class TmdbDetails : TmdbResult
{
    [JsonPropertyName("genres")] public List<TmdbGenre>? Genres { get; set; }
    [JsonPropertyName("runtime")] public int? Runtime { get; set; }
    [JsonPropertyName("episode_run_time")] public List<int>? EpisodeRunTime { get; set; }
    [JsonPropertyName("tagline")] public string? Tagline { get; set; }
    [JsonPropertyName("seasons")] public List<TmdbSeason>? Seasons { get; set; }
    [JsonPropertyName("watch/providers")] public TmdbWatchProviders? WatchProviders { get; set; }
    [JsonPropertyName("external_ids")] public TmdbExternalIds? ExternalIds { get; set; }

    /// <summary>Subscription services of a region.</summary>
    public List<TmdbProvider> Flatrate(string region)
        => WatchProviders?.Results?
            .FirstOrDefault(kv => string.Equals(kv.Key, region, StringComparison.OrdinalIgnoreCase)).Value?
            .Flatrate ?? new();
}

/// <summary>The videos of a title (<c>/{type}/{id}/videos</c>).</summary>
public class TmdbVideos
{
    [JsonPropertyName("results")] public List<TmdbVideo> Results { get; set; } = new();
}

/// <summary>One video of a title: a trailer, teaser, clip... on YouTube or Vimeo.</summary>
public class TmdbVideo
{
    [JsonPropertyName("key")] public string? Key { get; set; }
    [JsonPropertyName("site")] public string? Site { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("official")] public bool Official { get; set; }
    [JsonPropertyName("iso_639_1")] public string? Language { get; set; }
    [JsonPropertyName("published_at")] public string? PublishedAt { get; set; }
}
