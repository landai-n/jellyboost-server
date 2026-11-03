using System.Linq;
using Jellyboost.Data;
using MediaBrowser.Common.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyboost.Data;

/// <summary>Registration of the Jellyboost database.</summary>
public static class JellyboostDataExtensions
{
    /// <summary>
    /// Adds the Jellyboost database: its context factory, <see cref="JellyboostDatabase"/> and the hosted service that
    /// migrates <c>jellyboost.db</c> at startup. Safe to call several times.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddJellyboostData(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(JellyboostDatabase)))
        {
            return services;
        }

        services.AddDbContextFactory<JellyboostDbContext>((sp, options) =>
        {
            var paths = sp.GetRequiredService<IApplicationPaths>();
            options.UseSqlite($"Data Source={JellyboostDatabase.GetPath(paths.DataPath)}");
        });
        services.AddSingleton<JellyboostDatabase>();
        services.AddHostedService<JellyboostMigrationService>();
        return services;
    }
}
