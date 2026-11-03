using System.Xml.Serialization;

namespace Jellyboost.Archive.Configuration;

/// <summary>
/// Settings of the archive, stored by the server as <c>config/jellyboost-archive.xml</c> under <see cref="Key"/> and edited
/// through <c>GET/POST /System/Configuration/jellyboost-archive</c>. Changing the LTS root takes effect after a restart.
/// </summary>
[XmlRoot("ArchiveConfiguration")]
public class JellyboostArchiveConfiguration
{
    /// <summary>The named-configuration key.</summary>
    public const string Key = "jellyboost-archive";

    /// <summary>Gets or sets a value indicating whether archiving is on. Off, the server behaves like stock Jellyfin.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets the LTS root: a directory that is never a library path and is never enumerated. Empty turns archiving off.
    /// The <c>JELLYBOOST_LTS_ROOT</c> environment variable overrides it (and enables archiving), for tests and compose files.
    /// </summary>
    public string LtsRoot { get; set; } = string.Empty;

    /// <summary>Gets or sets the mover's rate in MB/s while any reader streams from a disk the mover uses (used by the mover).</summary>
    public int ThrottleWhileStreamingMBps { get; set; } = 20;

    /// <summary>Gets or sets the free space in GB to keep on STS when restoring (used by the mover).</summary>
    public int StsFreeSpaceMarginGB { get; set; } = 20;
}
