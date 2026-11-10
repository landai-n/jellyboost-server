using Jellyboost.Abstractions;
using MediaBrowser.Controller.Dto;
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
        var version = typeof(TrailersServiceCollectionExtensions).Assembly.GetName().Version?.ToString() ?? "1";
        services.AddHttpClient(TmdbTrailerVideos.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyboost-Trailers/" + version);
        });
        // Jellyboost.Languages registers the real one later; the last registration wins
        services.TryAddSingleton<IUserMetadataLanguage>(NullUserMetadataLanguage.Instance);
        services.TryAddSingleton<ProcessRunner>();
        services.TryAddSingleton<TrailerStore>();
        services.TryAddSingleton<TrailerLanguages>();
        services.TryAddSingleton<ITrailerVideoSource, TmdbTrailerVideos>();
        services.TryAddSingleton<TrailerFetcher>();
        services.TryAddSingleton<TrailerService>();
        services.AddHostedService(sp => sp.GetRequiredService<TrailerService>());
        return services;
    }

    /// <summary>Wraps upstream's <see cref="IDtoService"/> so trailers are listed in each person's language first; after the server's own registrations.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddJellyboostTrailerOrder(this IServiceCollection services)
    {
        var inner = services.LastOrDefault(d => d.ServiceType == typeof(IDtoService))
            ?? throw new InvalidOperationException("IDtoService is not registered yet: call AddJellyboostTrailerOrder after the server's own registrations.");
        services.Remove(inner);
        services.Add(ServiceDescriptor.Describe(
            typeof(IDtoService),
            sp => new TrailerOrderingDtoService((IDtoService)Build(sp, inner), sp.GetRequiredService<TrailerStore>(), sp.GetRequiredService<TrailerLanguages>()),
            inner.Lifetime));
        return services;
    }

    private static object Build(IServiceProvider sp, ServiceDescriptor descriptor)
        => descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(sp)
            ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!);
}
