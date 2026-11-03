using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Storage;
using Jellyboost.Discover.Tmdb;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Feeds;

/// <summary>Downloads Netflix's official weekly Top 10 and maps its titles to TMDB.</summary>
public class NetflixTop10Service
{
    public const string HttpClientName = "Discover.Netflix";
    public const string TsvUrl = "https://www.netflix.com/tudum/top10/data/all-weeks-countries.tsv";

    private readonly IHttpClientFactory _httpFactory;
    private readonly TmdbClient _tmdb;
    private readonly StateStore _store;
    private readonly FeedService _feeds;
    private readonly Func<JellyboostDiscoverConfiguration> _config;
    private readonly ILogger<NetflixTop10Service> _logger;

    public NetflixTop10Service(IHttpClientFactory httpFactory, TmdbClient tmdb, StateStore store, FeedService feeds, Func<JellyboostDiscoverConfiguration> config, ILogger<NetflixTop10Service> logger)
    {
        _httpFactory = httpFactory;
        _tmdb = tmdb;
        _store = store;
        _feeds = feeds;
        _config = config;
        _logger = logger;
    }

    public static string MapKey(string mediaType, string title) => mediaType + "|" + TitleMatcher.Normalize(title);

    public async Task RefreshAsync(IProgress<double> progress, CancellationToken ct)
    {
        var region = _config().Region;
        var http = _httpFactory.CreateClient(HttpClientName);
        Top10Snapshot snap;
        using (var res = await http.GetAsync(TsvUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            res.EnsureSuccessStatusCode();
            var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var disposeStream = stream.ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            snap = await NetflixTop10Parser.ParseAsync(reader, region, ct).ConfigureAwait(false);
        }

        progress.Report(50);
        if (snap.Entries.Count == 0)
        {
            _logger.LogWarning("Jellyboost Discover: the Netflix Top 10 has no entries for region {Region}", region);
        }

        var map = _store.LoadTitleMap();
        var mapChanged = false;
        var done = 0;
        foreach (var e in snap.Entries)
        {
            var key = MapKey(e.MediaType, e.ShowTitle);
            if (map.TryGetValue(key, out var id))
            {
                e.TmdbId = id;
            }
            else
            {
                // Netflix titles are English: search in English so exact-title matching works
                var results = await _tmdb.SearchAsync(e.ShowTitle, "en", ct).ConfigureAwait(false);
                var match = TitleMatcher.Pick(results.Results, e.MediaType, e.ShowTitle);
                if (match is not null)
                {
                    e.TmdbId = map[key] = match.Id;
                    mapChanged = true;
                }
                else
                {
                    _logger.LogInformation("Jellyboost Discover: no TMDB match for Netflix {Type} \"{Title}\"", e.MediaType, e.ShowTitle);
                }
            }

            progress.Report(50 + (50.0 * ++done / snap.Entries.Count));
        }

        if (mapChanged)
        {
            _store.SaveTitleMap(map);
        }

        _store.SaveTop10(snap);
        _feeds.ClearLists(RowKinds.Top10);
        _logger.LogInformation("Jellyboost Discover: Netflix Top 10 {Region} week {Week}: {Mapped}/{Total} titles matched",
            region, snap.Week, snap.Entries.Count(x => x.TmdbId is not null), snap.Entries.Count);
    }
}
