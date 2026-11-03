using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Jellyboost.Data;

/// <summary>Used by <c>dotnet ef migrations add</c> only.</summary>
public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<JellyboostDbContext>
{
    /// <inheritdoc />
    public JellyboostDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<JellyboostDbContext>()
            .UseSqlite("Data Source=jellyboost.design.db")
            .Options;
        return new JellyboostDbContext(options);
    }
}
