using Jellyboost.Archive.Api;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive.Migration;

/// <summary>Registration of the Archiverr migration.</summary>
public static class ArchiverrMigrationServiceCollectionExtensions
{
    /// <summary>Registers the migration service and its startup step.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddArchiverrMigration(this IServiceCollection services)
    {
        services.TryAddSingleton<ArchiverrMigrationService>();
        services.AddHostedService<ArchiverrMigrationStartup>();
        return services;
    }
}

/// <summary>
/// Runs the migration once, in the background, after the server has started (the library must be loaded). A failure is logged and
/// never stops the server. Nothing happens without an LTS root, an Archiverr database path, or when the marker row exists.
/// </summary>
public sealed class ArchiverrMigrationStartup : BackgroundService
{
    private readonly ArchiverrMigrationService _migration;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<ArchiverrMigrationStartup> _logger;

    /// <summary>Initializes a new instance of the <see cref="ArchiverrMigrationStartup"/> class.</summary>
    /// <param name="migration">The migration.</param>
    /// <param name="lifetime">The application lifetime.</param>
    /// <param name="logger">The logger.</param>
    public ArchiverrMigrationStartup(ArchiverrMigrationService migration, IHostApplicationLifetime lifetime, ILogger<ArchiverrMigrationStartup> logger)
    {
        _migration = migration;
        _lifetime = lifetime;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var options = _migration.ConfiguredOptions();
            if (string.IsNullOrWhiteSpace(options.DatabasePath))
            {
                return; // not configured: the common case, no log noise
            }

            var started = new TaskCompletionSource();
            using (_lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
            {
                await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            }

            await Task.Delay(options.StartupDelay, stoppingToken).ConfigureAwait(false);
            await _migration.RunIfNeededAsync(options, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
#pragma warning disable CA1031 // a migration problem must never keep the server from running
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogError(ex, "Archiverr migration failed");
        }
    }
}

/// <summary>Admin API of the one-time migration from Archiverr.</summary>
[ApiController]
[Route("Jellyboost/Archive/Migration")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces(System.Net.Mime.MediaTypeNames.Application.Json)]
public class ArchiverrMigrationController : ControllerBase
{
    private readonly ArchiverrMigrationService _migration;

    /// <summary>Initializes a new instance of the <see cref="ArchiverrMigrationController"/> class.</summary>
    /// <param name="migration">The migration.</param>
    public ArchiverrMigrationController(ArchiverrMigrationService migration)
    {
        _migration = migration;
    }

    /// <summary>
    /// Runs the Archiverr migration. A dry run (the default) reads only archiverr.db, STS and the Jellyfin database: it never
    /// touches LTS and changes nothing. A real run reads the archive disk once, records the files, and removes the stub libraries
    /// whose titles all migrated. Safe to run again.
    /// </summary>
    /// <param name="dryRun">True (default) to report only.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <response code="200">The report.</response>
    /// <returns>The report.</returns>
    [HttpPost("Archiverr")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ArchiverrMigrationReport>> Run([FromQuery] bool dryRun = true, CancellationToken cancellationToken = default)
        // a real run is not tied to the request: a closed tab or a proxy timeout must not stop it halfway
        => await _migration.RunAsync(null, dryRun, dryRun ? cancellationToken : CancellationToken.None).ConfigureAwait(false);
}
