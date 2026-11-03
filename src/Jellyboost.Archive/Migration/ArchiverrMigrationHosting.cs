using Jellyboost.Archive.Api;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyboost.Archive.Migration;

/// <summary>Registration of the Archiverr migration.</summary>
public static class ArchiverrMigrationServiceCollectionExtensions
{
    /// <summary>Registers the migration service; it runs only when an administrator asks (the Archive page or the endpoint).</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddArchiverrMigration(this IServiceCollection services)
    {
        services.TryAddSingleton<ArchiverrMigrationService>();
        return services;
    }
}

/// <summary>Admin API of the one-time migration from Archiverr.</summary>
[ApiController]
[Route("Jellyboost/Archive/Migration")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces(System.Net.Mime.MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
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
