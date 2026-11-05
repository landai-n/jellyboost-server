using Jellyboost.Services;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Grab;

/// <summary>Registration of the jellyboost-grab client.</summary>
public static class GrabServiceCollectionExtensions
{
    /// <summary>
    /// Registers the connection provider and the one <see cref="IGrabClient"/>. The <c>jellyboost-grab</c> settings are found by the
    /// server in this assembly, which must be one of the assemblies with parts. Safe to call from every feature that needs the client.
    /// The archive registers the <see cref="GrabLtsGuard"/> over its LTS root; without one no path is refused.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddJellyboostGrab(this IServiceCollection services)
    {
        services.AddJellyboostServices();
        var version = typeof(GrabServiceCollectionExtensions).Assembly.GetName().Version?.ToString() ?? "1";
        services.AddHttpClient(GrabClient.HttpClientName, c =>
        {
            // each call sets its own limit: a search takes minutes, a lookup seconds
            c.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyboost-Grab/" + version);
        });
        services.TryAddSingleton<IGrabConnectionProvider>(sp => GrabConnectionProvider.Create(
            sp.GetRequiredService<IServerConfigurationManager>(),
            sp.GetRequiredService<ILogger<GrabConnectionProvider>>(),
            sp.GetService<IServiceRegistry>()));
        services.TryAddSingleton<IGrabClient>(sp => new GrabClient(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IGrabConnectionProvider>(),
            sp.GetRequiredService<ILogger<GrabClient>>(),
            sp.GetService<GrabLtsGuard>()));
        return services;
    }
}
