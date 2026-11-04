using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyboost.Prune;

/// <summary>Registration of the automatic pruning.</summary>
public static class PruneServiceCollectionExtensions
{
    /// <summary>
    /// Registers the pruning services. The controller, the nightly task and the <c>jellyboost-prune</c> settings are found by
    /// the server in this assembly, which must be one of the assemblies with parts. Needs the archive services
    /// (<c>AddJellyboostArchive</c>); the right to keep a title comes from <see cref="Jellyboost.Abstractions.IDiscoverRequestRights"/>
    /// when Discover is registered.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddJellyboostPrune(this IServiceCollection services)
    {
        services.TryAddSingleton<PruneNoticeStore>();
        services.TryAddSingleton<PruneKeepForeverStore>();
        services.TryAddSingleton<PruneSpaceReader>();
        services.TryAddSingleton<PruneCandidateFinder>();
        services.TryAddSingleton<PruneExecutor>();
        services.TryAddSingleton<PruneService>();
        return services;
    }
}
