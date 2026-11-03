using MediaBrowser.Common.Configuration;

namespace Jellyboost.Archive.Configuration;

/// <summary>Registers <see cref="JellyboostArchiveConfiguration"/> as the named server configuration <c>jellyboost-archive</c>.</summary>
public class ArchiveConfigurationFactory : IConfigurationFactory
{
    /// <inheritdoc />
    public IEnumerable<ConfigurationStore> GetConfigurations()
    {
        return new[]
        {
            new ConfigurationStore
            {
                ConfigurationType = typeof(JellyboostArchiveConfiguration),
                Key = JellyboostArchiveConfiguration.Key,
            },
        };
    }
}
