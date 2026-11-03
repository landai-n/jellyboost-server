using Microsoft.Extensions.DependencyInjection;

namespace Jellyboost.Archive.Arr;

/// <summary>Registration of the arr archive client.</summary>
public static class ArrArchiveServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IArrArchiveClient"/>. The host supplies the connection provider (adapting Discover's
    /// Radarr/Sonarr settings and the arr-releases settings) and the LTS root.
    /// </summary>
    /// <param name="services">Services.</param>
    /// <param name="connections">Connection provider factory.</param>
    /// <param name="ltsRoot">LTS root provider.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddJellyboostArrArchive(
        this IServiceCollection services,
        Func<IServiceProvider, IArrConnectionProvider> connections,
        Func<IServiceProvider, Func<string?>> ltsRoot)
    {
        services.AddHttpClient(ArrArchiveOptions.HttpClientName);
        services.AddSingleton<ArrArchiveOptions>();
        services.AddSingleton<ArrPathMapOptions>();
        services.AddSingleton<IArrConnectionProvider>(connections);
        services.AddSingleton(sp => new ArrLtsGuard(ltsRoot(sp)));
        services.AddSingleton(sp => new ArrPathMapper(() => sp.GetRequiredService<ArrPathMapOptions>(), sp.GetRequiredService<ArrLtsGuard>()));
        services.AddSingleton<IArrArchiveClient, ArrArchiveClient>();
        return services;
    }
}
