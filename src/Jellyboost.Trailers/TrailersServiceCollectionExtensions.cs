using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyboost.Trailers;

/// <summary>Registration of the preview trailers.</summary>
public static class TrailersServiceCollectionExtensions
{
    /// <summary>
    /// Registers the preview trailers. The controller, the nightly task and the <c>jellyboost-trailers</c> settings are found by the
    /// server in this assembly, which must be one of the assemblies with parts.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddJellyboostTrailers(this IServiceCollection services)
    {
        services.TryAddSingleton<ProcessRunner>();
        services.TryAddSingleton<TrailerStore>();
        services.TryAddSingleton<TrailerFetcher>();
        services.TryAddSingleton<TrailerService>();
        services.AddHostedService(sp => sp.GetRequiredService<TrailerService>());
        return services;
    }
}
