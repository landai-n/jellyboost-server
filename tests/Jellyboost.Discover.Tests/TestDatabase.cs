using Jellyboost.Data;
using Jellyboost.Discover.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyboost.Discover.Tests;

/// <summary>A throw-away <c>jellyboost.db</c> in a temp folder, migrated like at server startup.</summary>
public sealed class TestDatabase : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jellyboost-test-" + Guid.NewGuid().ToString("N"));
    private readonly TestFactory _factory;

    public TestDatabase()
    {
        Directory.CreateDirectory(_dir);
        DatabasePath = JellyboostDatabase.GetPath(_dir);
        _factory = new TestFactory(DatabasePath);
        Database = new JellyboostDatabase(_factory, NullLogger<JellyboostDatabase>.Instance);
    }

    public string DatabasePath { get; }

    public JellyboostDatabase Database { get; }

    /// <summary>A store over the same file, like after a server restart.</summary>
    public StateStore NewStore() => new(new JellyboostDatabase(_factory, NullLogger<JellyboostDatabase>.Instance), NullLogger<StateStore>.Instance);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Database.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class TestFactory : IDbContextFactory<JellyboostDbContext>
    {
        private readonly DbContextOptions<JellyboostDbContext> _options;

        public TestFactory(string path)
        {
            _options = new DbContextOptionsBuilder<JellyboostDbContext>().UseSqlite("Data Source=" + path).Options;
        }

        public JellyboostDbContext CreateDbContext() => new(_options);
    }
}
