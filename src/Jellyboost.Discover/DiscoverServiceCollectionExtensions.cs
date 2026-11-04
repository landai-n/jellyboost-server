using System.Net;
using Jellyboost.Data;
using Jellyboost.Discover.Arr;
using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Live;
using Jellyboost.Discover.Storage;
using Jellyboost.Discover.Tmdb;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover;

/// <summary>Registration of Jellyboost Discover.</summary>
public static class DiscoverServiceCollectionExtensions
{
    public static ArrInstanceOptions RadarrOptions(JellyboostDiscoverConfiguration c) => new()
    {
        Url = c.RadarrUrl,
        ApiKey = c.RadarrApiKey,
        QualityProfileId = c.RadarrQualityProfileId,
        RootFolder = c.RadarrRootFolder,
        MinimumAvailability = c.RadarrMinimumAvailability,
    };

    public static ArrInstanceOptions SonarrOptions(JellyboostDiscoverConfiguration c) => new()
    {
        Url = c.SonarrUrl,
        ApiKey = c.SonarrApiKey,
        QualityProfileId = c.SonarrQualityProfileId,
        RootFolder = c.SonarrRootFolder,
    };

    public static TmdbOptions TmdbOptionsOf(JellyboostDiscoverConfiguration c) => new()
    {
        Url = string.IsNullOrWhiteSpace(c.TmdbBaseUrl) ? JellyboostDiscoverConfiguration.DefaultTmdbBaseUrl : c.TmdbBaseUrl,
        Token = c.TmdbToken,
    };

    /// <summary>
    /// Registers the services of Jellyboost Discover (feeds, TMDB/Radarr/Sonarr clients, state store, live WebSocket
    /// listener, settings). The controller, scheduled tasks and the <c>jellyboost-discover</c> settings are found by the
    /// server in this assembly, which must be one of the assemblies with parts.
    /// </summary>
    public static IServiceCollection AddJellyboostDiscover(this IServiceCollection services)
    {
        services.AddJellyboostData();

        var version = typeof(DiscoverServiceCollectionExtensions).Assembly.GetName().Version?.ToString() ?? "1";

        foreach (var name in new[] { TmdbClient.HttpClientName, ArrClient.HttpClientName })
        {
            services.AddHttpClient(name, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(20);
                c.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyboost-Discover/" + version);
            });
        }

        services.AddHttpClient(NetflixTop10Service.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromMinutes(3);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; Jellyboost-Discover/" + version + ")");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All });

        // read on every call, so saved settings apply without a restart
        services.AddSingleton<Func<JellyboostDiscoverConfiguration>>(sp =>
        {
            var manager = sp.GetRequiredService<IServerConfigurationManager>();
            return () => manager.GetConfiguration<JellyboostDiscoverConfiguration>(JellyboostDiscoverConfiguration.Key);
        });
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<Func<JellyboostDiscoverConfiguration>>();
            return new TmdbClient(
                sp.GetRequiredService<IHttpClientFactory>(),
                () => TmdbOptionsOf(config()),
                sp.GetRequiredService<ILogger<TmdbClient>>());
        });
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<Func<JellyboostDiscoverConfiguration>>();
            return new ArrLibrary(
                new ArrClient(ArrKind.Radarr, sp.GetRequiredService<IHttpClientFactory>(), () => RadarrOptions(config()), sp.GetRequiredService<ILogger<ArrClient>>()),
                new ArrClient(ArrKind.Sonarr, sp.GetRequiredService<IHttpClientFactory>(), () => SonarrOptions(config()), sp.GetRequiredService<ILogger<ArrClient>>()),
                sp.GetRequiredService<ILogger<ArrLibrary>>());
        });
        services.AddSingleton<StateStore>();
        services.AddSingleton<LibraryIndex>();
        services.AddSingleton<WatchHistory>();
        // each user's TMDB language; Jellyboost.Languages registers the real one later (the last registration wins)
        services.TryAddSingleton<Jellyboost.Abstractions.IUserMetadataLanguage>(Jellyboost.Abstractions.NullUserMetadataLanguage.Instance);
        services.AddSingleton<FeedService>();
        services.AddSingleton<Jellyboost.Abstractions.IDiscoverRequestRights, DiscoverRequestRights>();
        services.AddSingleton<NetflixTop10Service>();
        services.AddSingleton<CatalogSnapshotService>();
        services.AddSingleton<DiscoverLiveWebSocketListener>();
        services.AddSingleton<IWebSocketListener>(sp => sp.GetRequiredService<DiscoverLiveWebSocketListener>());
        services.AddSingleton<DiscoverPluginImporter>();
        services.AddSingleton<Jellyboost.Abstractions.IArchiveWatchlistSource, DiscoverArchiveWatchlist>(); // requests the archive policy must not archive

        // the import goes first: it saves the settings, which must not wipe the imported lists through the watcher
        services.AddHostedService<DiscoverImportService>();
        services.AddHostedService<DiscoverConfigWatcher>();
        services.AddJellyboostArchiveArrFromDiscover(); // the archive talks to Radarr/Sonarr with these settings
        return services;
    }
}
