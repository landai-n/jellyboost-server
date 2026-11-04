using System.Xml.Serialization;

namespace Jellyboost.Releases.Configuration;

/// <summary>
/// Settings of the arr-releases integration, stored by the server as <c>config/jellyboost-releases.xml</c> under <see cref="Key"/>
/// and edited through <c>GET/POST /System/Configuration/jellyboost-releases</c>. The environment variables
/// <c>ARR_RELEASES_URL</c> and <c>ARR_RELEASES_TOKEN_FILE</c> override them. Read on every call: changes apply without a restart.
/// </summary>
[XmlRoot("ReleasesConfiguration")]
public class JellyboostReleasesConfiguration
{
    /// <summary>The named-configuration key.</summary>
    public const string Key = "jellyboost-releases";

    /// <summary>Gets or sets the base URL of the arr-releases service as seen from the server; empty = not configured.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the path of a file holding the bearer token of the service (a mounted secret). The token itself is never
    /// stored in the settings, logged or returned by the API.
    /// </summary>
    public string TokenFile { get; set; } = string.Empty;
}
