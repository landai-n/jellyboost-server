using System.Xml.Serialization;
using MediaBrowser.Common.Configuration;

namespace Jellyboost.Prune.Configuration;

/// <summary>
/// Settings of the automatic pruning, stored by the server as <c>config/jellyboost-prune.xml</c> under <see cref="Key"/> and
/// edited through <c>GET/POST /System/Configuration/jellyboost-prune</c>. Read on every run: changes apply without a restart.
/// </summary>
[XmlRoot("PruneConfiguration")]
public class JellyboostPruneConfiguration
{
    /// <summary>The named-configuration key.</summary>
    public const string Key = "jellyboost-prune";

    /// <summary>Gets or sets a value indicating whether titles are announced and deleted when storage runs low. Off by default: look at the preview first.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the free space, in percent of STS and LTS together, under which titles start to be announced.</summary>
    public int LowFreePercent { get; set; } = 10;

    /// <summary>Gets or sets the free space, in percent, that the announced titles must bring storage back to.</summary>
    public int TargetFreePercent { get; set; } = 15;

    /// <summary>Gets or sets how many days people have to keep a title between its announcement and its deletion.</summary>
    public int NoticeDays { get; set; } = 7;

    /// <summary>Gets or sets the minimum number of days since a title was added before it can be announced.</summary>
    public int MinAgeDays { get; set; } = 90;

    /// <summary>Gets or sets the most titles announced, and the most pruned, in 24 hours without an administrator confirming.</summary>
    public int MaxTitlesPerNight { get; set; } = 20;

    /// <summary>Gets or sets the most gigabytes announced, and the most pruned, in 24 hours without an administrator confirming.</summary>
    public int MaxGigabytesPerNight { get; set; } = 500;
}

/// <summary>Registers <see cref="JellyboostPruneConfiguration"/> as the named server configuration <c>jellyboost-prune</c>.</summary>
public class PruneConfigurationFactory : IConfigurationFactory
{
    /// <inheritdoc />
    public IEnumerable<ConfigurationStore> GetConfigurations()
    {
        return new[]
        {
            new ConfigurationStore
            {
                ConfigurationType = typeof(JellyboostPruneConfiguration),
                Key = JellyboostPruneConfiguration.Key,
            },
        };
    }
}
