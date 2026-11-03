using System.Globalization;
using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Tmdb;
using Jellyboost.Discover.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Feeds;

/// <summary>Daily snapshot of each service's catalogue, feeding the "Recently added" rows.</summary>
public class CatalogSnapshotService
{
    /// <summary>The most popular titles: deep enough that ranking churn rarely looks like an arrival.</summary>
    public const int PopularPages = 25;
    /// <summary>Plus the latest releases, which are the bulk of the real arrivals.</summary>
    public const int LatestPages = 5;

    private readonly TmdbClient _tmdb;
    private readonly StateStore _store;
    private readonly FeedService _feeds;
    private readonly Func<JellyboostDiscoverConfiguration> _config;
    private readonly ILogger<CatalogSnapshotService> _logger;

    public CatalogSnapshotService(TmdbClient tmdb, StateStore store, FeedService feeds, Func<JellyboostDiscoverConfiguration> config, ILogger<CatalogSnapshotService> logger)
    {
        _tmdb = tmdb;
        _store = store;
        _feeds = feeds;
        _config = config;
        _logger = logger;
    }

    public async Task SnapshotAsync(IProgress<double> progress, bool force, CancellationToken ct)
    {
        var cfg = _config();
        var services = cfg.EffectiveServices().Where(s => s.Enabled).ToList();
        var today = DateTime.UtcNow.Date;
        var state = _store.LoadCatalog();
        var day = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (state.LastRun == day && !force)
        {
            _logger.LogInformation("Jellyboost Discover: catalogues already snapshotted today");
            return;
        }

        var steps = services.Count * 2;
        var step = 0;

        foreach (var service in services)
        {
            foreach (var type in new[] { "movie", "tv" })
            {
                var ids = new HashSet<int>();
                await CollectAsync(ids, service.ProviderId, type, "popularity.desc", PopularPages, cfg, today, ct).ConfigureAwait(false);
                await CollectAsync(ids, service.ProviderId, type, type == "movie" ? "primary_release_date.desc" : "first_air_date.desc", LatestPages, cfg, today, ct).ConfigureAwait(false);

                var baseline = !CatalogTracker.HasBaseline(state, service.ProviderId, type);
                var added = CatalogTracker.Record(state, service.ProviderId, type, ids, DateOnly.FromDateTime(today));
                if (baseline)
                {
                    _logger.LogInformation("Jellyboost Discover: {Service} {Type}: baseline of {Count} titles", service.Name, type, ids.Count);
                }
                else
                {
                    _logger.LogInformation("Jellyboost Discover: {Service} {Type}: {Count} titles scanned, {Added} new", service.Name, type, ids.Count, added);
                }
                _store.SaveCatalog(state);
                progress.Report(100.0 * ++step / steps);
            }
        }

        state.LastRun = day;
        _store.SaveCatalog(state);
        _feeds.ClearLists(RowKinds.Recent);
    }

    private async Task CollectAsync(HashSet<int> ids, int providerId, string type, string sortBy, int pages, JellyboostDiscoverConfiguration cfg, DateTime today, CancellationToken ct)
    {
        for (var page = 1; page <= pages; page++)
        {
            var query = new Dictionary<string, string>
            {
                ["page"] = page.ToString(CultureInfo.InvariantCulture),
                ["watch_region"] = cfg.Region,
                ["with_watch_providers"] = providerId.ToString(CultureInfo.InvariantCulture),
                ["sort_by"] = sortBy,
                [type == "movie" ? "primary_release_date.lte" : "first_air_date.lte"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            };
            var res = await _tmdb.DiscoverAsync(type, query, ct).ConfigureAwait(false);
            foreach (var r in res.Results)
            {
                ids.Add(r.Id);
            }

            if (page >= res.TotalPages)
            {
                break;
            }
        }
    }
}
