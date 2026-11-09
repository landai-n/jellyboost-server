using System.Collections.Concurrent;
using Jellyboost.Discover.Clients;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Tmdb;

public class TmdbOptions
{
    public string Url { get; set; } = "https://api.themoviedb.org/3";
    /// <summary>API Read Access Token (v4, sent as Bearer) or v3 API key (sent as api_key).</summary>
    public string Token { get; set; } = string.Empty;
}

/// <summary>Thin TMDB API v3 client: lists, search, details, genres and watch providers.</summary>
public class TmdbClient : ApiClient
{
    public const string HttpClientName = "Discover.Tmdb";

    private static readonly TimeSpan ReferenceCacheTtl = TimeSpan.FromHours(24);

    private readonly Func<TmdbOptions> _options;
    private readonly ConcurrentDictionary<string, (DateTime At, List<TmdbProvider> Providers)> _providers = new();
    private readonly ConcurrentDictionary<string, (DateTime At, List<TmdbGenre> Genres)> _genres = new();

    public TmdbClient(IHttpClientFactory httpFactory, Func<TmdbOptions> options, ILogger<TmdbClient> logger)
        : base(httpFactory, HttpClientName, logger)
    {
        _options = options;
    }

    protected override string ServiceName => "TMDB";

    protected override HttpRequestMessage Build(HttpMethod method, string pathAndQuery)
    {
        var o = _options();
        if (string.IsNullOrWhiteSpace(o.Token) || string.IsNullOrWhiteSpace(o.Url))
        {
            throw NotConfigured("TMDB token");
        }

        var token = o.Token.Trim();
        var url = o.Url.TrimEnd('/') + "/" + pathAndQuery.TrimStart('/');
        // a v4 read access token is a JWT; anything else is a v3 API key
        var bearer = token.Contains('.', StringComparison.Ordinal);
        if (!bearer)
        {
            url += (url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "api_key=" + Escape(token);
        }

        var req = new HttpRequestMessage(method, url);
        if (bearer)
        {
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        return req;
    }

    public void InvalidateReference()
    {
        _providers.Clear();
        _genres.Clear();
    }

    /// <summary>GET /discover/movie or /discover/tv with raw TMDB query parameters.</summary>
    public Task<TmdbPage> DiscoverAsync(string mediaType, IDictionary<string, string> query, CancellationToken ct)
        => SendAsync<TmdbPage>(Build(HttpMethod.Get, $"discover/{Type(mediaType)}?{QueryString(query)}"), ct);

    /// <summary>Movies, series and people matching a text (multi search).</summary>
    public Task<TmdbPage> SearchAsync(string text, string language, CancellationToken ct)
        => SendAsync<TmdbPage>(Build(HttpMethod.Get, $"search/multi?query={Escape(text)}&page=1&include_adult=false&language={Escape(language)}"), ct);

    /// <summary>Movies or series whose title matches a text, best match first, on every service.</summary>
    public Task<TmdbPage> SearchTitlesAsync(string mediaType, string text, string language, int page, CancellationToken ct)
        => SendAsync<TmdbPage>(Build(HttpMethod.Get, $"search/{Type(mediaType)}?query={Escape(text)}&page={page}&include_adult=false&language={Escape(language)}"), ct);

    /// <summary>Details with watch providers and external ids (TVDB id).</summary>
    public Task<TmdbDetails> DetailsAsync(string mediaType, int tmdbId, string language, CancellationToken ct)
        => SendAsync<TmdbDetails>(Build(HttpMethod.Get, $"{Type(mediaType)}/{tmdbId}?language={Escape(language)}&append_to_response={Escape("watch/providers,external_ids")}"), ct);

    /// <summary>The videos of a title in some languages ("fr,en,null": null is a video without a language).</summary>
    public Task<TmdbVideos> VideosAsync(string mediaType, int tmdbId, string languages, CancellationToken ct)
        => SendAsync<TmdbVideos>(Build(HttpMethod.Get, $"{Type(mediaType)}/{tmdbId}/videos?include_video_language={Escape(languages)}"), ct);

    /// <summary>Every poster of a title, in every language (what Jellyfin's TMDB image provider chooses from).</summary>
    public Task<TmdbImages> ImagesAsync(string mediaType, int tmdbId, CancellationToken ct)
        => SendAsync<TmdbImages>(Build(HttpMethod.Get, $"{Type(mediaType)}/{tmdbId}/images"), ct);

    /// <summary>TMDB's recommendations for a title (one page of 20, best first).</summary>
    public Task<TmdbPage> RecommendationsAsync(string mediaType, int tmdbId, string language, CancellationToken ct, int page = 1)
        => SendAsync<TmdbPage>(Build(HttpMethod.Get, $"{Type(mediaType)}/{tmdbId}/recommendations?language={Escape(language)}&page={page}"), ct);

    /// <summary>Watch providers of a region (movies and tv merged), with their logos. Cached 24 h.</summary>
    public async Task<List<TmdbProvider>> GetProvidersAsync(string region, CancellationToken ct)
    {
        if (_providers.TryGetValue(region, out var hit) && DateTime.UtcNow - hit.At < ReferenceCacheTtl)
        {
            return hit.Providers;
        }

        var lists = await Task.WhenAll(
            SendAsync<TmdbProviderList>(Build(HttpMethod.Get, $"watch/providers/movie?watch_region={Escape(region)}"), ct),
            SendAsync<TmdbProviderList>(Build(HttpMethod.Get, $"watch/providers/tv?watch_region={Escape(region)}"), ct)).ConfigureAwait(false);
        var merged = lists.SelectMany(l => l?.Results ?? new()).GroupBy(p => p.Id).Select(g => g.First()).ToList();
        _providers[region] = (DateTime.UtcNow, merged);
        return merged;
    }

    /// <summary>Genres for "movie" or "tv" in a language. Cached 24 h.</summary>
    public async Task<List<TmdbGenre>> GetGenresAsync(string mediaType, string language, CancellationToken ct)
    {
        var key = mediaType + ":" + language;
        if (_genres.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < ReferenceCacheTtl)
        {
            return hit.Genres;
        }

        var list = await SendAsync<TmdbGenreList>(Build(HttpMethod.Get, $"genre/{Type(mediaType)}/list?language={Escape(language)}"), ct).ConfigureAwait(false);
        var genres = list?.Genres ?? new();
        _genres[key] = (DateTime.UtcNow, genres);
        return genres;
    }

    /// <summary>Checks the token (config page).</summary>
    public async Task TestAsync(CancellationToken ct)
        => await SendAsync<TmdbGenreList>(Build(HttpMethod.Get, "genre/movie/list?language=en"), ct).ConfigureAwait(false);

    private static string Type(string mediaType) => mediaType == "movie" ? "movie" : "tv";
}
