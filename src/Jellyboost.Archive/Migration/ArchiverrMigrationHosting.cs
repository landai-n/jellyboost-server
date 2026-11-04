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
    /// whose titles all migrated. Safe to run again. A real run takes minutes: pass <c>wait=false</c> to start it and follow it
    /// with <c>Archiverr/Status</c> instead of holding the request open.
    /// </summary>
    /// <param name="dryRun">True (default) to report only.</param>
    /// <param name="wait">True (default) to wait for the report; false to start the run in the background and return at once.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <response code="200">The report (wait=true).</response>
    /// <response code="202">The run started (wait=false); the status.</response>
    /// <response code="409">A run is already in progress (wait=false); the status.</response>
    /// <returns>The report, or the status when not waiting.</returns>
    [HttpPost("Archiverr")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(JellyboostArchiverrMigrationStatus), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(JellyboostArchiverrMigrationStatus), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ArchiverrMigrationReport>> Run([FromQuery] bool dryRun = true, [FromQuery] bool wait = true, CancellationToken cancellationToken = default)
    {
        if (!wait)
        {
            // nobody waits for the response, dry run included: the run must not be tied to the request
            var started = _migration.TryStartInBackground(null, dryRun);
            var status = _migration.GetStatus();
            return StatusCode(started ? StatusCodes.Status202Accepted : StatusCodes.Status409Conflict, status);
        }

        // a real run is not tied to the request: a closed tab or a proxy timeout must not stop it halfway
        return await _migration.RunAsync(null, dryRun, dryRun ? cancellationToken : CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Gets the state of the migration: the run in progress, and the report of the last finished run.</summary>
    /// <response code="200">The status.</response>
    /// <returns>The status.</returns>
    [HttpGet("Archiverr/Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<JellyboostArchiverrMigrationStatus> GetStatus()
        => _migration.GetStatus();
}
