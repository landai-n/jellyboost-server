using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover;

/// <summary>Runs <see cref="DiscoverPluginImporter"/> at startup; a failure is logged and never stops the server.</summary>
public class DiscoverImportService : IHostedService
{
    private readonly DiscoverPluginImporter _importer;
    private readonly ILogger<DiscoverImportService> _logger;

    public DiscoverImportService(DiscoverPluginImporter importer, ILogger<DiscoverImportService> logger)
    {
        _importer = importer;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _importer.RunAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // an import problem must never keep the server from starting
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogError(e, "Jellyboost Discover: importing from the Discoverr plugin failed");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
