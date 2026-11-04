using Jellyboost.Archive;
using Jellyboost.Archive.Arr; // the AddJellyboostArrArchive extension
using Jellyboost.Discover.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ArchiveArr = Jellyboost.Archive.Arr;

namespace Jellyboost.Discover;

/// <summary>
/// Feeds the archive's Sonarr/Radarr client with the connections configured for Discover (<c>jellyboost-discover</c>:
/// RadarrUrl/RadarrApiKey, SonarrUrl/SonarrApiKey), so the Archive assembly never depends on Discover's. Read on every call, so
/// changed settings apply without a restart.
/// </summary>
public static class ArchiveArrAdapter
{
    /// <summary>Registers <see cref="ArchiveArr.IArrArchiveClient"/> over Discover's arr settings.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddJellyboostArchiveArrFromDiscover(this IServiceCollection services)
    {
        return services.AddJellyboostArrArchive(
            sp =>
            {
                var config = sp.GetRequiredService<Func<JellyboostDiscoverConfiguration>>();
                return new ArchiveArr.DelegateArrConnectionProvider(kind =>
                {
                    var c = config();
                    return kind == ArchiveArr.ArrServiceKind.Radarr
                        ? new ArchiveArr.ArrConnection(c.RadarrUrl, c.RadarrApiKey)
                        : new ArchiveArr.ArrConnection(c.SonarrUrl, c.SonarrApiKey);
                },

                // arr-releases is set up in Jellyboost.Releases, when that is registered: the snapshot then records the tier
                sp.GetService<Func<ArchiveArr.ArrReleasesConnection?>>());
            },
            sp => () => sp.GetRequiredService<ArchiveOptions>().LtsRoot);
    }
}
