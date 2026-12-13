using Jellyboost.Services.Api;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Jellyboost.Services;

/// <summary>Registration of the service registry.</summary>
public static class ServicesServiceCollectionExtensions
{
    /// <summary>The name of the <see cref="HttpClient"/> that asks services for their health.</summary>
    public const string HttpClientName = "jellyboost-services";

    /// <summary>
    /// Registers the registry, its hosted scan and the guard on the Jellyboost named configurations. The controller is found by the server in this assembly, which must be one of the
    /// assemblies with parts. Safe to call from every feature that needs the registry.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddJellyboostServices(this IServiceCollection services)
    {
        services.AddHttpClient(HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(2));
        services.TryAddSingleton(_ => new ServiceRegistryOptions { Directory = Environment.GetEnvironmentVariable(ServiceRegistryOptions.DirectoryVariable) is { Length: > 0 } d ? d : "/jellyboost-services" });
        services.TryAddSingleton<ServiceRegistry>();
        services.TryAddSingleton<IServiceRegistry>(sp => sp.GetRequiredService<ServiceRegistry>());
        services.TryAddSingleton<IUserLanguageList>(sp => new StoreLanguageList(sp.GetRequiredService<Jellyboost.Languages.UserLanguageStore>()));
        services.AddHostedService(sp => sp.GetRequiredService<ServiceRegistry>());
        services.TryAddSingleton<JellyboostConfigurationGuard>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<MvcOptions>, JellyboostConfigurationGuard.Setup>());
        return services;
    }
}
