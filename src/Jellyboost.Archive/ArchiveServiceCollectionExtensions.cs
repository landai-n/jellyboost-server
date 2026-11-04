using Jellyboost.Archive.Configuration;
using Jellyboost.Data;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyboost.Archive;

/// <summary>Registration of the Jellyboost archive.</summary>
public static class ArchiveServiceCollectionExtensions
{
    /// <summary>
    /// Registers the archive inventory (also exposed as <see cref="Jellyboost.Abstractions.IArchiveInventory"/>), the
    /// preparation and mover-facing services and the startup that plugs the inventory into the upstream hooks. The named
    /// configuration <c>jellyboost-archive</c> is found by the server in this assembly, which must be one of the assemblies
    /// with parts. Without an LTS root nothing is plugged in and the server behaves like stock Jellyfin.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddJellyboostArchive(this IServiceCollection services)
    {
        services.AddJellyboostData();
        services.TryAddSingleton(sp => ArchiveOptions.From(
            sp.GetRequiredService<IServerConfigurationManager>().GetConfiguration<JellyboostArchiveConfiguration>(JellyboostArchiveConfiguration.Key),
            Environment.GetEnvironmentVariable(ArchiveOptions.LtsRootVariable)));
        services.TryAddSingleton<ArchiveInventory>();
        services.TryAddSingleton<Jellyboost.Abstractions.IArchiveInventory>(sp => sp.GetRequiredService<ArchiveInventory>());
        services.TryAddSingleton<FileReaderRegistry>();
        services.TryAddSingleton<Jellyboost.Abstractions.IFileReaderRegistry>(sp => sp.GetRequiredService<FileReaderRegistry>());
        services.TryAddSingleton<IArchiveDiskInfo, SystemArchiveDiskInfo>();
        services.TryAddSingleton<ArchivePreparationService>();
        services.TryAddSingleton<ArchiveJobStore>();
        services.TryAddSingleton<ArchiveRequestPlanner>();
        services.TryAddSingleton<PlayedMarkService>();
        services.TryAddSingleton<ArchiveWatchLoader>();
        services.TryAddSingleton<ArchivePolicy>();
        services.TryAddSingleton<ArchiveMover>();
        services.TryAddSingleton<ArchiveService>();
        services.TryAddSingleton<ArchiveReconciler>();
        services.TryAddSingleton<ArchiveWorker>();
        services.TryAddSingleton<ArchiveTriggers>();
        services.AddHostedService<ArchiveStartup>();
        services.AddHostedService(sp => sp.GetRequiredService<ArchiveWorker>());
        services.AddHostedService(sp => sp.GetRequiredService<ArchiveTriggers>());
        services.AddHostedService(sp => sp.GetRequiredService<PlayedMarkService>());
        services.AddHostedService(sp => sp.GetRequiredService<ArchiveReconciler>());
        services.TryAddSingleton<PrerollWarmup>();
        services.AddHostedService(sp => sp.GetRequiredService<PrerollWarmup>());
        return services;
    }
}
