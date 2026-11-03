using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Data;

/// <summary>
/// Owns <c>jellyboost.db</c>: its location, and applying the migrations once before anything uses it.
/// </summary>
public sealed class JellyboostDatabase : IDisposable
{
    /// <summary>The file name of the database, inside the server data path.</summary>
    public const string FileName = "jellyboost.db";

    private readonly IDbContextFactory<JellyboostDbContext> _factory;
    private readonly ILogger<JellyboostDatabase> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile bool _migrated;

    /// <summary>
    /// Initializes a new instance of the <see cref="JellyboostDatabase"/> class.
    /// </summary>
    /// <param name="factory">The context factory.</param>
    /// <param name="logger">The logger.</param>
    public JellyboostDatabase(IDbContextFactory<JellyboostDbContext> factory, ILogger<JellyboostDatabase> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    /// <summary>Gets the full path of the database file for a given data path.</summary>
    /// <param name="dataPath">The server data path.</param>
    /// <returns>The path of <c>jellyboost.db</c>.</returns>
    public static string GetPath(string dataPath) => Path.Combine(dataPath, FileName);

    /// <summary>Creates a context; the database is migrated first (once per process).</summary>
    /// <returns>A new context, to be disposed by the caller.</returns>
    public JellyboostDbContext CreateContext()
    {
        EnsureMigrated();
        return _factory.CreateDbContext();
    }

    /// <summary>Applies the pending migrations, once per process. Safe to call from any thread.</summary>
    public void EnsureMigrated()
    {
        if (_migrated)
        {
            return;
        }

        _lock.Wait();
        try
        {
            if (_migrated)
            {
                return;
            }

            using var context = _factory.CreateDbContext();
            Migrate(context);
            _migrated = true;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Applies the pending migrations, once per process.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task EnsureMigratedAsync(CancellationToken cancellationToken)
    {
        if (_migrated)
        {
            return;
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_migrated)
            {
                return;
            }

            var context = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (context.ConfigureAwait(false))
            {
                await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Jellyboost database is up to date");
            }

            _migrated = true;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _lock.Dispose();

    private void Migrate(JellyboostDbContext context)
    {
        context.Database.Migrate();
        _logger.LogInformation("Jellyboost database is up to date");
    }
}
