using MediaBrowser.Common.Configuration;

namespace Jellyboost.Releases.Configuration;

/// <summary>Registers <see cref="JellyboostReleasesConfiguration"/> as the named server configuration <c>jellyboost-releases</c>.</summary>
public class ReleasesConfigurationFactory : IConfigurationFactory
{
    /// <inheritdoc />
    public IEnumerable<ConfigurationStore> GetConfigurations()
    {
        return new[]
        {
            new ConfigurationStore
            {
                ConfigurationType = typeof(JellyboostReleasesConfiguration),
                Key = JellyboostReleasesConfiguration.Key,
            },
        };
    }
}
