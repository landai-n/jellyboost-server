using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Providers.Plugins.Tmdb;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Languages.Tmdb;

/// <summary>One language of a title on TMDB.</summary>
/// <param name="Tag">The TMDB tag, <c>language-REGION</c> (<c>fr-FR</c>).</param>
/// <param name="Title">The title (a movie's title, a series' or collection's name).</param>
/// <param name="Overview">The overview.</param>
/// <param name="Tagline">The tagline.</param>
public sealed record TmdbTranslation(string Tag, string? Title, string? Overview, string? Tagline);

/// <summary>An episode of a season on TMDB, in one language.</summary>
/// <param name="Number">The episode number.</param>
/// <param name="Name">The name.</param>
/// <param name="Overview">The overview.</param>
public sealed record TmdbEpisodeText(int Number, string? Name, string? Overview);

/// <summary>A season and its episodes on TMDB, in one language.</summary>
/// <param name="Name">The season name.</param>
/// <param name="Overview">The season overview.</param>
/// <param name="Episodes">The episodes.</param>
public sealed record TmdbSeasonText(string? Name, string? Overview, IReadOnlyList<TmdbEpisodeText> Episodes);

/// <summary>A TMDB genre in one language.</summary>
/// <param name="Id">The TMDB genre id.</param>
/// <param name="Name">The name.</param>
public sealed record TmdbGenre(int Id, string Name);

/// <summary>Where translations come from. TMDB in the server; a fake in the tests.</summary>
public interface ITmdbTranslationSource
{
    /// <summary>Gets every language of a movie, a series or a collection (<c>/{kind}/{id}/translations</c>), in one call.</summary>
    /// <param name="kind"><c>movie</c>, <c>tv</c> or <c>collection</c>.</param>
    /// <param name="tmdbId">The TMDB id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The languages; empty when TMDB does not know the title.</returns>
    Task<IReadOnlyList<TmdbTranslation>> GetTranslationsAsync(string kind, int tmdbId, CancellationToken ct);

    /// <summary>Gets a season and all its episodes in one language (<c>/tv/{id}/season/{n}?language=</c>).</summary>
    /// <param name="seriesTmdbId">The series' TMDB id.</param>
    /// <param name="seasonNumber">The season number.</param>
    /// <param name="language">The language.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The season, or null when TMDB does not know it.</returns>
    Task<TmdbSeasonText?> GetSeasonAsync(int seriesTmdbId, int seasonNumber, string language, CancellationToken ct);

    /// <summary>Gets TMDB's movie or TV genres in one language (<c>/genre/{kind}/list?language=</c>).</summary>
    /// <param name="kind"><c>movie</c> or <c>tv</c>.</param>
    /// <param name="language">The language.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The genres; empty when TMDB has none.</returns>
    Task<IReadOnlyList<TmdbGenre>> GetGenresAsync(string kind, string language, CancellationToken ct);
}

/// <summary>
/// Thin TMDB v3 client for translations, with the key of Jellyfin's TMDB metadata plugin (its configured key, else the built-in
/// one), so there is nothing to configure. At most about 10 requests a second; a 429 waits as TMDB asks, once.
/// </summary>
public sealed class TmdbTranslationClient : ITmdbTranslationSource, IDisposable
{
    /// <summary>The name of the HTTP client.</summary>
    public const string HttpClientName = "Jellyboost.Languages.Tmdb";

    private static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(100);

    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<TmdbTranslationClient> _logger;
    private readonly SemaphoreSlim _throttle = new(1, 1);
    private DateTime _next = DateTime.MinValue;

    /// <summary>Initializes a new instance of the <see cref="TmdbTranslationClient"/> class.</summary>
    /// <param name="httpFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger.</param>
    public TmdbTranslationClient(IHttpClientFactory httpFactory, ILogger<TmdbTranslationClient> logger)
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
    public async Task<IReadOnlyList<TmdbTranslation>> GetTranslationsAsync(string kind, int tmdbId, CancellationToken ct)
    {
        var id = tmdbId.ToString(CultureInfo.InvariantCulture);
        if (kind == "collection")
        {
            var collection = await GetAsync<TranslationsBody>($"collection/{id}/translations", ct).ConfigureAwait(false);
            return collection is null ? [] : Map(new DetailsBody { Translations = collection });
        }

        // the details carry the original language and title, which the translation in that language leaves out
        var body = await GetAsync<DetailsBody>($"{kind}/{id}?append_to_response=translations", ct).ConfigureAwait(false);
        return body is null ? [] : Map(body);
    }

    /// <summary>
    /// The languages of a title. TMDB leaves the title of the original language empty, since it is the original title
    /// ("Mon garçon", in French, has an empty French title): that title is filled from the original title, in an entry
    /// added when TMDB has none in that language.
    /// </summary>
    /// <param name="body">The details with their translations.</param>
    /// <returns>The languages.</returns>
    internal static IReadOnlyList<TmdbTranslation> Map(DetailsBody body)
    {
        var original = Blank(body.OriginalLanguage)?.ToLowerInvariant();
        var originalTitle = Blank(body.OriginalTitle ?? body.OriginalName);
        var translations = (body.Translations?.Translations ?? [])
            .Where(t => !string.IsNullOrEmpty(t.Language))
            .Select(t => new TmdbTranslation(
                string.IsNullOrEmpty(t.Country) ? t.Language! : t.Language + "-" + t.Country,
                Blank(t.Data?.Title ?? t.Data?.Name) ?? (t.Language == original ? originalTitle : null),
                Blank(t.Data?.Overview),
                Blank(t.Data?.Tagline)))
            .ToList();
        if (original is not null && originalTitle is not null && !translations.Any(t => LanguageTags.Base(t.Tag) == original))
        {
            translations.Add(new TmdbTranslation(original, originalTitle, null, null));
        }

        return translations;
    }

    /// <inheritdoc />
    public async Task<TmdbSeasonText?> GetSeasonAsync(int seriesTmdbId, int seasonNumber, string language, CancellationToken ct)
    {
        var path = $"tv/{seriesTmdbId.ToString(CultureInfo.InvariantCulture)}/season/{seasonNumber.ToString(CultureInfo.InvariantCulture)}?language={Uri.EscapeDataString(language)}";
        var body = await GetAsync<SeasonBody>(path, ct).ConfigureAwait(false);
        return body is null
            ? null
            : new TmdbSeasonText(Blank(body.Name), Blank(body.Overview), body.Episodes.Select(e => new TmdbEpisodeText(e.EpisodeNumber, Blank(e.Name), Blank(e.Overview))).ToArray());
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TmdbGenre>> GetGenresAsync(string kind, string language, CancellationToken ct)
    {
        var body = await GetAsync<GenresBody>($"genre/{kind}/list?language={Uri.EscapeDataString(language)}", ct).ConfigureAwait(false);
        return body?.Genres
            .Where(g => !string.IsNullOrWhiteSpace(g.Name))
            .Select(g => new TmdbGenre(g.Id, g.Name!.Trim()))
            .ToArray() ?? [];
    }

    /// <inheritdoc />
    public void Dispose() => _throttle.Dispose();

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<T?> GetAsync<T>(string pathAndQuery, CancellationToken ct)
        where T : class
    {
        var separator = pathAndQuery.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        var url = $"https://api.themoviedb.org/3/{pathAndQuery}{separator}api_key={ApiKey}";
        for (var attempt = 0; ; attempt++)
        {
            await WaitTurnAsync(ct).ConfigureAwait(false);
            using var res = await _httpFactory.CreateClient(HttpClientName).GetAsync(url, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (res.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0)
            {
                var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2);
                _logger.LogInformation("TMDB asks to slow down; waiting {Seconds} s", wait.TotalSeconds);
                await Task.Delay(wait, ct).ConfigureAwait(false);
                continue;
            }

            res.EnsureSuccessStatusCode();
            return await res.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false);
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

    /// <summary>A movie's or a series' details, with its translations appended.</summary>
    internal sealed class DetailsBody
    {
        [JsonPropertyName("original_language")]
        public string? OriginalLanguage { get; set; }

        [JsonPropertyName("original_title")]
        public string? OriginalTitle { get; set; }

        [JsonPropertyName("original_name")]
        public string? OriginalName { get; set; }

        [JsonPropertyName("translations")]
        public TranslationsBody? Translations { get; set; }
    }

    /// <summary>The translations of a title.</summary>
    internal sealed class TranslationsBody
    {
        [JsonPropertyName("translations")]
        public List<TranslationEntry> Translations { get; set; } = [];
    }

    /// <summary>One translation.</summary>
    internal sealed class TranslationEntry
    {
        [JsonPropertyName("iso_639_1")]
        public string? Language { get; set; }

        [JsonPropertyName("iso_3166_1")]
        public string? Country { get; set; }

        [JsonPropertyName("data")]
        public TranslationData? Data { get; set; }
    }

    /// <summary>The text of one translation.</summary>
    internal sealed class TranslationData
    {
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("overview")]
        public string? Overview { get; set; }

        [JsonPropertyName("tagline")]
        public string? Tagline { get; set; }
    }

    private sealed class SeasonBody
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("overview")]
        public string? Overview { get; set; }

        [JsonPropertyName("episodes")]
        public List<EpisodeEntry> Episodes { get; set; } = [];
    }

    private sealed class EpisodeEntry
    {
        [JsonPropertyName("episode_number")]
        public int EpisodeNumber { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("overview")]
        public string? Overview { get; set; }
    }

    private sealed class GenresBody
    {
        [JsonPropertyName("genres")]
        public List<GenreEntry> Genres { get; set; } = [];
    }

    private sealed class GenreEntry
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }
}
