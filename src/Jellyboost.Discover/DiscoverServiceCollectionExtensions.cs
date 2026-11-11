using System.Net;
using Jellyboost.Data;
using Jellyboost.Archive.Grab;
using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Grab;
using Jellyboost.Grab;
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
    public static TmdbOptions TmdbOptionsOf(JellyboostDiscoverConfiguration c) => new()
    {
        Url = string.IsNullOrWhiteSpace(c.TmdbBaseUrl) ? JellyboostDiscoverConfiguration.DefaultTmdbBaseUrl : c.TmdbBaseUrl,
        Token = c.TmdbToken,
    };

    /// <summary>
    /// Registers the services of Jellyboost Discover (feeds, TMDB client, jellyboost-grab library, state store, live WebSocket
    /// listener, settings). The controller, scheduled tasks and the <c>jellyboost-discover</c> settings are found by the
    /// server in this assembly, which must be one of the assemblies with parts.
    /// </summary>
    public static IServiceCollection AddJellyboostDiscover(this IServiceCollection services)
    {
        services.AddJellyboostData();

        var version = typeof(DiscoverServiceCollectionExtensions).Assembly.GetName().Version?.ToString() ?? "1";

        services.AddHttpClient(TmdbClient.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyboost-Discover/" + version);
        });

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
        services.AddJellyboostGrabArchive(); // the one jellyboost-grab client, shared with the archive and the "better version" feature
        services.AddSingleton<GrabLibrary>();
        services.AddSingleton<StateStore>();
        services.AddSingleton<LibraryIndex>();
        services.AddSingleton<PosterResolver>();
        services.AddSingleton<WatchHistory>();
        // each user's TMDB language; Jellyboost.Languages registers the real one later (the last registration wins)
        services.TryAddSingleton<Jellyboost.Abstractions.IUserMetadataLanguage>(Jellyboost.Abstractions.NullUserMetadataLanguage.Instance);
        services.AddSingleton<FeedService>();
        services.AddSingleton<MissingService>();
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
        return services;
    }
}
