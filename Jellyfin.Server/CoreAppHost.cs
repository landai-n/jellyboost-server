using System;
using System.Collections.Generic;
using System.Reflection;
using Emby.Server.Implementations;
using Emby.Server.Implementations.Session;
using Jellyboost.Archive; // JELLYBOOST: Archive registration
using Jellyboost.Discover; // JELLYBOOST: Discover registration
using Jellyboost.Languages; // JELLYBOOST: per-user languages registration
using Jellyboost.Prune; // JELLYBOOST: automatic pruning registration
using Jellyboost.Releases; // JELLYBOOST: arr-releases registration
using Jellyboost.Trailers; // JELLYBOOST: preview trailers registration
using Jellyfin.Api.WebSocketListeners;
using Jellyfin.Database.Implementations;
using Jellyfin.Drawing;
using Jellyfin.Drawing.Skia;
using Jellyfin.LiveTv;
using Jellyfin.Server.Implementations.Activity;
using Jellyfin.Server.Implementations.Devices;
using Jellyfin.Server.Implementations.Events;
using Jellyfin.Server.Implementations.Extensions;
using Jellyfin.Server.Implementations.Security;
using Jellyfin.Server.Implementations.Trickplay;
using Jellyfin.Server.Implementations.Users;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.BaseItemManager;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Lyrics;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Security;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.Activity;
using MediaBrowser.Providers.Lyric;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Server
{
    /// <summary>
    /// Implementation of the abstract <see cref="ApplicationHost" /> class.
    /// </summary>
    public class CoreAppHost : ApplicationHost
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="CoreAppHost" /> class.
        /// </summary>
        /// <param name="applicationPaths">The <see cref="ServerApplicationPaths" /> to be used by the <see cref="CoreAppHost" />.</param>
        /// <param name="loggerFactory">The <see cref="ILoggerFactory" /> to be used by the <see cref="CoreAppHost" />.</param>
        /// <param name="options">The <see cref="StartupOptions" /> to be used by the <see cref="CoreAppHost" />.</param>
        /// <param name="startupConfig">The <see cref="IConfiguration" /> to be used by the <see cref="CoreAppHost" />.</param>
        public CoreAppHost(
            IServerApplicationPaths applicationPaths,
            ILoggerFactory loggerFactory,
            IStartupOptions options,
            IConfiguration startupConfig)
            : base(
                applicationPaths,
                loggerFactory,
                options,
                startupConfig)
        {
        }

        /// <inheritdoc/>
        protected override void RegisterServices(IServiceCollection serviceCollection)
        {
            // Register an image encoder
            bool useSkiaEncoder = SkiaEncoder.IsNativeLibAvailable();
            Type imageEncoderType = useSkiaEncoder
                ? typeof(SkiaEncoder)
                : typeof(NullImageEncoder);
            serviceCollection.AddSingleton(typeof(IImageEncoder), imageEncoderType);

            // Log a warning if the Skia encoder could not be used
            if (!useSkiaEncoder)
            {
                Logger.LogWarning("Skia not available. Will fallback to {ImageEncoder}.", nameof(NullImageEncoder));
            }

            serviceCollection.AddEventServices();
            serviceCollection.AddSingleton<IBaseItemManager, BaseItemManager>();
            serviceCollection.AddSingleton<IEventManager, EventManager>();

            serviceCollection.AddSingleton<IActivityManager, ActivityManager>();
            serviceCollection.AddSingleton<IUserManager, UserManager>();
            serviceCollection.AddSingleton<IAuthenticationProvider, DefaultAuthenticationProvider>();
            serviceCollection.AddSingleton<IAuthenticationProvider, InvalidAuthProvider>();
            serviceCollection.AddSingleton<IPasswordResetProvider, DefaultPasswordResetProvider>();
            serviceCollection.AddSingleton<IDisplayPreferencesManager, DisplayPreferencesManager>();
            serviceCollection.AddSingleton<IDeviceManager, DeviceManager>();
            serviceCollection.AddSingleton<ITrickplayManager, TrickplayManager>();

            // TODO search the assemblies instead of adding them manually?
            serviceCollection.AddSingleton<IWebSocketListener, SessionWebSocketListener>();
            serviceCollection.AddSingleton<IWebSocketListener, ActivityLogWebSocketListener>();
            serviceCollection.AddSingleton<IWebSocketListener, ScheduledTasksWebSocketListener>();
            serviceCollection.AddSingleton<IWebSocketListener, SessionInfoWebSocketListener>();

            serviceCollection.AddSingleton<IAuthorizationContext, AuthorizationContext>();

            serviceCollection.AddScoped<IAuthenticationManager, AuthenticationManager>();

            foreach (var type in GetExportTypes<ILyricProvider>())
            {
                serviceCollection.AddSingleton(typeof(ILyricProvider), type);
            }

            foreach (var type in GetExportTypes<ILyricParser>())
            {
                serviceCollection.AddSingleton(typeof(ILyricParser), type);
            }

            serviceCollection.AddJellyboostDiscover(); // JELLYBOOST: Discover feeds, clients, state and live WebSocket (src/Jellyboost.Discover)

            serviceCollection.AddJellyboostArchive(); // JELLYBOOST: tiered storage inventory and mover (src/Jellyboost.Archive)

            serviceCollection.AddJellyboostReleases(); // JELLYBOOST: "better version" API over jellyboost-grab (src/Jellyboost.Releases)

            serviceCollection.AddJellyboostPrune(); // JELLYBOOST: "Leaving Jellyboost soon" automatic pruning (src/Jellyboost.Prune)

            serviceCollection.AddJellyboostTrailers(); // JELLYBOOST: preview trailers for the cards' hover previews (src/Jellyboost.Trailers)

            base.RegisterServices(serviceCollection);

            serviceCollection.AddJellyboostTrailerOrder(); // JELLYBOOST: trailers listed in each person's language first; wraps IDtoService, so after the base registrations (src/Jellyboost.Trailers)

            serviceCollection.AddJellyboostLanguages(); // JELLYBOOST: per-user metadata language; wraps IDtoService and IItemRepository, so after the base registrations (src/Jellyboost.Languages)
        }

        /// <inheritdoc />
        protected override IEnumerable<Assembly> GetAssembliesWithPartsInternal()
        {
            // Jellyfin.Server
            yield return typeof(CoreAppHost).Assembly;

            // Jellyfin.Database.Implementations
            yield return typeof(JellyfinDbContext).Assembly;

            // Jellyfin.Server.Implementations
            yield return typeof(ServiceCollectionExtensions).Assembly;

            // Jellyfin.LiveTv
            yield return typeof(LiveTvManager).Assembly;

            yield return typeof(Jellyboost.Discover.DiscoverServiceCollectionExtensions).Assembly; // JELLYBOOST: Discover controller, scheduled tasks and settings
            yield return typeof(Jellyboost.Archive.ArchiveServiceCollectionExtensions).Assembly; // JELLYBOOST: archive settings (jellyboost-archive)
            yield return typeof(Jellyboost.Services.ServicesServiceCollectionExtensions).Assembly; // JELLYBOOST: Services controller (service registry and endpoints)
            yield return typeof(Jellyboost.Grab.GrabServiceCollectionExtensions).Assembly; // JELLYBOOST: jellyboost-grab settings (jellyboost-grab)
            yield return typeof(Jellyboost.Releases.ReleasesServiceCollectionExtensions).Assembly; // JELLYBOOST: Releases controller
            yield return typeof(Jellyboost.Prune.PruneServiceCollectionExtensions).Assembly; // JELLYBOOST: Prune controller, scheduled task and settings (jellyboost-prune)
            yield return typeof(Jellyboost.Languages.LanguagesServiceCollectionExtensions).Assembly; // JELLYBOOST: Languages controller and scheduled task
            yield return typeof(Jellyboost.Trailers.TrailersServiceCollectionExtensions).Assembly; // JELLYBOOST: Trailers controller, scheduled task and settings (jellyboost-trailers)
        }
    }
}
