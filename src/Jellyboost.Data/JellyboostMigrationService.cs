using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Jellyboost.Data;

/// <summary>
/// Applies the <c>jellyboost.db</c> migrations at server startup, with the other hosted services
/// (upstream's own <c>jellyfin.db</c> migrations are run by <c>JellyfinMigrationService</c> before the host starts).
/// </summary>
public sealed class JellyboostMigrationService : IHostedService
{
    private readonly JellyboostDatabase _database;

    /// <summary>
    /// Initializes a new instance of the <see cref="JellyboostMigrationService"/> class.
    /// </summary>
    /// <param name="database">The Jellyboost database.</param>
    public JellyboostMigrationService(JellyboostDatabase database)
    {
        _database = database;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => _database.EnsureMigratedAsync(cancellationToken);

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
