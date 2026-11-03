using MediaBrowser.Common.Configuration;

namespace Jellyboost.Discover.Configuration;

/// <summary>Registers <see cref="JellyboostDiscoverConfiguration"/> as the named server configuration <c>jellyboost-discover</c>.</summary>
public class DiscoverConfigurationFactory : IConfigurationFactory
{
    public IEnumerable<ConfigurationStore> GetConfigurations()
    {
        return new[]
        {
            new ConfigurationStore
            {
                ConfigurationType = typeof(JellyboostDiscoverConfiguration),
                Key = JellyboostDiscoverConfiguration.Key,
            },
        };
    }
}
