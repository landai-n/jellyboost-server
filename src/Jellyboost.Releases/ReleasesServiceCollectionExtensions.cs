using Jellyboost.Archive.Arr;
using Jellyboost.Releases.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Releases;

/// <summary>Registration of the arr-releases integration.</summary>
public static class ReleasesServiceCollectionExtensions
{
    /// <summary>
    /// Registers the arr-releases client and the service behind the "better version" API. The controller and the
    /// <c>jellyboost-releases</c> settings are found by the server in this assembly, which must be one of the assemblies with
    /// parts. Needs the archive services (<c>AddJellyboostArchive</c>); the rights come from <see cref="Jellyboost.Abstractions.IDiscoverRequestRights"/>
    /// when Discover is registered.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddJellyboostReleases(this IServiceCollection services)
    {
        var version = typeof(ReleasesServiceCollectionExtensions).Assembly.GetName().Version?.ToString() ?? "1";
        services.AddHttpClient(ReleasesClient.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyboost-Releases/" + version);
        });
        services.TryAddSingleton<IReleasesConnectionProvider>(sp => ReleasesConnectionProvider.Create(
            sp.GetRequiredService<IServerConfigurationManager>(),
            sp.GetRequiredService<ILogger<ReleasesConnectionProvider>>()));

        // the archive looks the tier of a file up in arr-releases when it snapshots the arr, with the same connection
        services.TryAddSingleton<Func<ArrReleasesConnection?>>(sp => () =>
        {
            try
            {
                var c = sp.GetRequiredService<IReleasesConnectionProvider>().Get();
                return c is null ? null : new ArrReleasesConnection(c.BaseUrl.ToString(), c.Token);
            }
            catch (ReleasesException)
            {
                return null;
            }
        });
        services.TryAddSingleton<IReleasesClient, ReleasesClient>();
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
