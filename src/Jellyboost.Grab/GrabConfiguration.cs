using System.Xml.Serialization;
using MediaBrowser.Common.Configuration;

namespace Jellyboost.Grab;

/// <summary>
/// Overrides of the jellyboost-grab connection, stored by the server as <c>config/jellyboost-grab.xml</c> under <see cref="Key"/>.
/// Normally empty: jellyboost-grab announces its URL and token in the services folder. The environment variables
/// <c>JELLYBOOST_GRAB_URL</c> and <c>JELLYBOOST_GRAB_TOKEN_FILE</c> override the URL and the token file in turn. Read on every call.
/// </summary>
[XmlRoot("GrabConfiguration")]
public class JellyboostGrabConfiguration
{
    /// <summary>The named-configuration key.</summary>
    public const string Key = "jellyboost-grab";

    /// <summary>Gets or sets the base URL of the service as seen from the server; empty = the one the service announced.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the path of a file holding the bearer token (a mounted secret). Preferred to <see cref="Token"/>: the file is
    /// read again when it changes, and the secret stays out of the settings.
    /// </summary>
    public string TokenFile { get; set; } = string.Empty;

    /// <summary>Gets or sets the bearer token itself, used when <see cref="TokenFile"/> names no file; empty = the one the service announced.</summary>
    public string Token { get; set; } = string.Empty;
}

/// <summary>Registers <see cref="JellyboostGrabConfiguration"/> as the named server configuration <c>jellyboost-grab</c>.</summary>
public class GrabConfigurationFactory : IConfigurationFactory
{
    /// <inheritdoc />
    public IEnumerable<ConfigurationStore> GetConfigurations()
    {
        return new[]
        {
            new ConfigurationStore
            {
                ConfigurationType = typeof(JellyboostGrabConfiguration),
                Key = JellyboostGrabConfiguration.Key,
            },
        };
    }
}
