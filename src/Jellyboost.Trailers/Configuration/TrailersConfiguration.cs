using System.Xml.Serialization;
using MediaBrowser.Common.Configuration;

namespace Jellyboost.Trailers.Configuration;

/// <summary>
/// Settings of the preview trailers, stored by the server as <c>config/jellyboost-trailers.xml</c> under <see cref="Key"/> and
/// edited through <c>GET/POST /System/Configuration/jellyboost-trailers</c>. Read on every use: changes apply without a restart.
/// </summary>
[XmlRoot("TrailersConfiguration")]
public class JellyboostTrailersConfiguration
{
    /// <summary>The named-configuration key.</summary>
    public const string Key = "jellyboost-trailers";

    /// <summary>Gets or sets a value indicating whether trailers are downloaded for new movies and series.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the height trailers are stored at (pixels; the width follows the picture).</summary>
    public int Height { get; set; } = 576;

    /// <summary>Gets or sets where trailers are stored. Empty: <c>jellyboost/trailers</c> in the server's data folder.</summary>
    public string Directory { get; set; } = string.Empty;

    /// <summary>Gets or sets the yt-dlp to run. Empty: an updatable copy in the data folder, else the one in the image.</summary>
    public string YtDlpPath { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the nightly task updates the data folder's copy of yt-dlp (YouTube changes often).</summary>
    public bool UpdateYtDlp { get; set; } = true;

    /// <summary>Gets or sets the longest video taken as a trailer, in seconds (longer ones are featurettes or whole episodes).</summary>
    public int MaxDurationSeconds { get; set; } = 420;

    /// <summary>Gets or sets how many days to wait before trying a trailer that could not be downloaded again.</summary>
    public int RetryDays { get; set; } = 7;
}

/// <summary>Registers <see cref="JellyboostTrailersConfiguration"/> as the named server configuration <c>jellyboost-trailers</c>.</summary>
public class TrailersConfigurationFactory : IConfigurationFactory
{
    /// <inheritdoc />
    public IEnumerable<ConfigurationStore> GetConfigurations()
    {
        return new[]
        {
            new ConfigurationStore
            {
                ConfigurationType = typeof(JellyboostTrailersConfiguration),
                Key = JellyboostTrailersConfiguration.Key,
            },
        };
    }
}
