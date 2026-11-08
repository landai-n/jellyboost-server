using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Jellyboost.Abstractions;
using MediaBrowser.Providers.Plugins.Tmdb;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Languages.Tmdb;

/// <summary>An image of a title on TMDB.</summary>
/// <param name="FilePath">TMDB's file path (<c>/abc.jpg</c>).</param>
/// <param name="Language">The language of the text on it (<c>iso_639_1</c>), or null for none.</param>
/// <param name="VoteAverage">The vote average.</param>
/// <param name="VoteCount">The vote count.</param>
/// <param name="Width">The width of the original, in pixels.</param>
/// <param name="Height">The height of the original, in pixels.</param>
public sealed record TmdbImage(string FilePath, string? Language, double VoteAverage, int VoteCount, int Width, int Height) : IRankedImage;

/// <summary>The images of a title (or of a season: posters only) on TMDB.</summary>
/// <param name="Posters">The posters.</param>
/// <param name="Logos">The logos.</param>
/// <param name="Backdrops">The backdrops; those with a language are what Jellyfin calls thumbs.</param>
public sealed record TmdbImageSet(IReadOnlyList<TmdbImage> Posters, IReadOnlyList<TmdbImage> Logos, IReadOnlyList<TmdbImage> Backdrops);

/// <summary>Where per-language images come from. TMDB in the server; a fake in the tests.</summary>
public interface ITmdbImageSource
{
    /// <summary>Gets the images of a movie, a series or a season in some languages (<c>/{kind}/{id}[/season/{n}]/images</c>), in one call.</summary>
    /// <param name="kind"><c>movie</c> or <c>tv</c>.</param>
    /// <param name="tmdbId">The TMDB id (of the series, for a season).</param>
    /// <param name="seasonNumber">The season number, or null for the title itself.</param>
    /// <param name="languages">The ISO 639-1 codes wanted (<c>include_image_language</c>).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The images, or null when TMDB does not know the title.</returns>
    Task<TmdbImageSet?> GetImagesAsync(string kind, int tmdbId, int? seasonNumber, IReadOnlyCollection<string> languages, CancellationToken ct);

    /// <summary>Downloads a rendition of an image (<c>https://image.tmdb.org/t/p/{size}{filePath}</c>).</summary>
    /// <param name="size">The rendition: <c>w500</c>, <c>w780</c>, <c>w1280</c>, <c>original</c>.</param>
    /// <param name="filePath">TMDB's file path.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The bytes, or null when TMDB has no such image.</returns>
    Task<byte[]?> DownloadAsync(string size, string filePath, CancellationToken ct);
}

/// <summary>
/// Thin TMDB v3 client for the images in a language, with the key of Jellyfin's TMDB metadata plugin, like
/// <see cref="TmdbTranslationClient"/> (and its HTTP client). At most about 10 requests a second; a 429 waits once.
/// </summary>
public sealed class TmdbImageClient : ITmdbImageSource, IDisposable
{
    private static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(100);

    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<TmdbImageClient> _logger;
    private readonly SemaphoreSlim _throttle = new(1, 1);
    private DateTime _next = DateTime.MinValue;

    /// <summary>Initializes a new instance of the <see cref="TmdbImageClient"/> class.</summary>
    /// <param name="httpFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger.</param>
    public TmdbImageClient(IHttpClientFactory httpFactory, ILogger<TmdbImageClient> logger)
    {
        _httpFactory = httpFactory;
        _logger = logger;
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
    public async Task<TmdbImageSet?> GetImagesAsync(string kind, int tmdbId, int? seasonNumber, IReadOnlyCollection<string> languages, CancellationToken ct)
    {
        var path = $"{kind}/{tmdbId.ToString(CultureInfo.InvariantCulture)}";
        if (seasonNumber is { } n)
        {
            path += "/season/" + n.ToString(CultureInfo.InvariantCulture);
        }

        var url = $"https://api.themoviedb.org/3/{path}/images?include_image_language={Uri.EscapeDataString(string.Join(',', languages))}&api_key={ApiKey}";
        using var res = await SendAsync(url, ct).ConfigureAwait(false);
        if (res is null)
        {
            return null;
        }

        var body = await res.Content.ReadFromJsonAsync<ImagesBody>(ct).ConfigureAwait(false);
        return body is null ? null : new TmdbImageSet(Map(body.Posters), Map(body.Logos), Map(body.Backdrops));
    }

    /// <inheritdoc />
    public async Task<byte[]?> DownloadAsync(string size, string filePath, CancellationToken ct)
    {
        using var res = await SendAsync($"https://image.tmdb.org/t/p/{size}{filePath}", ct).ConfigureAwait(false);
        return res is null ? null : await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _throttle.Dispose();

    private static TmdbImage[] Map(List<ImageEntry>? images)
        => images?.Where(i => !string.IsNullOrEmpty(i.FilePath))
            .Select(i => new TmdbImage(i.FilePath!, string.IsNullOrEmpty(i.Language) || i.Language == "xx" ? null : i.Language, i.VoteAverage, i.VoteCount, i.Width, i.Height))
            .ToArray() ?? [];

    private async Task<HttpResponseMessage?> SendAsync(string url, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await WaitTurnAsync(ct).ConfigureAwait(false);
            var res = await _httpFactory.CreateClient(TmdbTranslationClient.HttpClientName).GetAsync(url, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                res.Dispose();
                return null;
            }

            if (res.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0)
            {
                var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2);
                res.Dispose();
                _logger.LogInformation("TMDB asks to slow down; waiting {Seconds} s", wait.TotalSeconds);
                await Task.Delay(wait, ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                res.EnsureSuccessStatusCode();
            }
            catch
            {
                res.Dispose();
                throw;
            }

            return res;
        }
    }

    private async Task WaitTurnAsync(CancellationToken ct)
    {
        await _throttle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wait = _next - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }

            _next = DateTime.UtcNow + Spacing;
        }
        finally
        {
            _throttle.Release();
        }
    }

    private sealed class ImagesBody
    {
        [JsonPropertyName("posters")]
        public List<ImageEntry>? Posters { get; set; }

        [JsonPropertyName("logos")]
        public List<ImageEntry>? Logos { get; set; }

        [JsonPropertyName("backdrops")]
        public List<ImageEntry>? Backdrops { get; set; }
    }

    private sealed class ImageEntry
    {
        [JsonPropertyName("file_path")]
        public string? FilePath { get; set; }

        [JsonPropertyName("iso_639_1")]
        public string? Language { get; set; }

        [JsonPropertyName("vote_average")]
        public double VoteAverage { get; set; }

        [JsonPropertyName("vote_count")]
        public int VoteCount { get; set; }

        [JsonPropertyName("width")]
        public int Width { get; set; }

        [JsonPropertyName("height")]
        public int Height { get; set; }
    }
}
