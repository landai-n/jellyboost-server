using Jellyboost.Grab;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyboost.Archive.Grab;

/// <summary>Registration of the jellyboost-grab archive client.</summary>
public static class GrabArchiveServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IGrabArchiveClient"/> over the shared jellyboost-grab client, and the <see cref="GrabLtsGuard"/> over the
    /// archive's LTS root, so that no archive path ever reaches the service.
    /// </summary>
    /// <param name="services">Services.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddJellyboostGrabArchive(this IServiceCollection services)
    {
        services.AddJellyboostGrab();
        services.TryAddSingleton(sp => new GrabLtsGuard(() => sp.GetRequiredService<ArchiveOptions>().LtsRoot));
        services.TryAddSingleton<GrabArchiveOptions>();
        services.TryAddSingleton<IGrabArchiveClient, GrabArchiveClient>();
        return services;
    }
}
