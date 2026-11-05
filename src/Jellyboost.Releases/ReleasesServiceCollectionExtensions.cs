using Jellyboost.Archive.Grab;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyboost.Releases;

/// <summary>Registration of the "better version" feature.</summary>
public static class ReleasesServiceCollectionExtensions
{
    /// <summary>
    /// Registers the service behind the "better version" API, over the shared jellyboost-grab client. The controller is found by the
    /// server in this assembly, which must be one of the assemblies with parts. Needs the archive services
    /// (<c>AddJellyboostArchive</c>); the rights come from <see cref="Jellyboost.Abstractions.IDiscoverRequestRights"/> when Discover is registered.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddJellyboostReleases(this IServiceCollection services)
    {
        services.AddJellyboostGrabArchive();
        services.TryAddSingleton<IReleasesClient, GrabReleasesClient>();
        services.TryAddSingleton<IReleasesFileSource, InventoryReleasesFileSource>();
        services.TryAddSingleton<ReleasesPreparationOptions>();
        services.TryAddSingleton<ITitleLanguageSource, TitleLanguageCache>();
        services.TryAddSingleton<ILocalTierSource, LocalTierSource>();
        services.TryAddSingleton<ReleasesPreparationService>();
        services.TryAddSingleton<IReleasesPreparation>(sp => sp.GetRequiredService<ReleasesPreparationService>());
        services.AddHostedService(sp => sp.GetRequiredService<ReleasesPreparationService>());
        services.TryAddSingleton<ReleasesService>();
        return services;
    }
}
