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

    /// <summary>Gets or sets the hour (local time) at which the daily window for deferred LTS deletes opens; -1 = no window (deletes run only while LTS is already awake).</summary>
    public int LtsDeleteWindowStartHour { get; set; } = -1;

    /// <summary>Gets or sets the hour (local time) at which that window closes.</summary>
    public int LtsDeleteWindowEndHour { get; set; } = -1;

    /// <summary>Gets or sets how many MB a prewarm reads from an archived file to spin its disk up.</summary>
    public int PrewarmMB { get; set; } = 4;

    /// <summary>
    /// Gets or sets the path of Archiverr's <c>archiverr.db</c> as this server sees it. Set together with the LTS root, it makes the
    /// one-time migration from Archiverr run at startup (see <c>POST /Jellyboost/Archive/Migration/Archiverr</c> for a dry run).
    /// </summary>
    public string ArchiverrDatabasePath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the stub roots of Archiverr (for instance <c>/media/archived/movies</c>); the last segment is the category.
    /// Empty: library paths in a folder called <c>archived</c> are taken.
    /// </summary>
    public List<string> ArchiverrStubRoots { get; set; } = new();
}
