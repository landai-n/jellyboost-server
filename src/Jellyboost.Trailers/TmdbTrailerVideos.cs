using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Providers.Plugins.Tmdb;

namespace Jellyboost.Trailers;

/// <summary>Where the videos of a title come from, with their language. TMDB in the server; a fake in the tests.</summary>
public interface ITrailerVideoSource
{
    /// <summary>Gets the YouTube videos of a movie or series in some languages, and those without one.</summary>
    /// <param name="kind"><c>movie</c> or <c>tv</c>.</param>
    /// <param name="tmdbId">The TMDB id.</param>
    /// <param name="languages">The two-letter languages wanted.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The videos, or null when TMDB does not know the title.</returns>
    Task<IReadOnlyList<TrailerVideo>?> GetAsync(string kind, int tmdbId, IReadOnlyCollection<string> languages, CancellationToken cancellationToken);
}

/// <summary><c>/{kind}/{id}/videos</c> on TMDB v3, with the key of Jellyfin's TMDB metadata plugin.</summary>
public sealed class TmdbTrailerVideos : ITrailerVideoSource
{
    /// <summary>The named HTTP client.</summary>
    public const string HttpClientName = "Jellyboost-Trailers";

    private readonly IHttpClientFactory _httpFactory;

    /// <summary>Initializes a new instance of the <see cref="TmdbTrailerVideos"/> class.</summary>
    /// <param name="httpFactory">The HTTP client factory.</param>
    public TmdbTrailerVideos(IHttpClientFactory httpFactory)
    {
        _httpFactory = httpFactory;
    }

    private static string ApiKey
    {
        get
        {
            var key = Plugin.Instance?.Configuration.TmdbApiKey;
            return string.IsNullOrWhiteSpace(key) ? TmdbUtils.ApiKey : key;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TrailerVideo>?> GetAsync(string kind, int tmdbId, IReadOnlyCollection<string> languages, CancellationToken cancellationToken)
    {
        var wanted = string.Join(',', languages.Append("null"));
        var url = $"https://api.themoviedb.org/3/{kind}/{tmdbId.ToString(CultureInfo.InvariantCulture)}/videos?include_video_language={Uri.EscapeDataString(wanted)}&api_key={ApiKey}";
        using var res = await _httpFactory.CreateClient(HttpClientName).GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<Body>(cancellationToken).ConfigureAwait(false);
        return body?.Results?
            .Where(v => string.Equals(v.Site, "YouTube", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v.Key))
            .Select(v => new TrailerVideo(v.Key!, v.Name, v.Type, v.Language, v.Official, v.PublishedAt))
            .ToList() ?? [];
    }

    private sealed class Body
    {
        [JsonPropertyName("results")]
        public List<Entry>? Results { get; set; }
    }

    private sealed class Entry
    {
        [JsonPropertyName("key")]
        public string? Key { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("site")]
        public string? Site { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("official")]
        public bool Official { get; set; }

        [JsonPropertyName("iso_639_1")]
        public string? Language { get; set; }

        [JsonPropertyName("published_at")]
        public string? PublishedAt { get; set; }
    }
}
