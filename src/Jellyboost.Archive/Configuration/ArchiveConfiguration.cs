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

    /// <summary>Gets or sets a value indicating whether the seconds of an intro (pre-roll) are used to warm up the title behind it. Works with or without an LTS root.</summary>
    public bool PrerollWarmupEnabled { get; set; } = true;

    /// <summary>Gets or sets how many MB of an STS file are read to warm the page cache during an intro (0 = off). Archived files use <see cref="PrewarmMB"/> instead.</summary>
    public int PrerollStsHeadMB { get; set; } = 16;

    /// <summary>Gets or sets a value indicating whether embedded text subtitles of an STS title are extracted into the cache during an intro.</summary>
    public bool PrerollExtractSubtitles { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the nightly policy archives idle items by itself. Off by default: look at the preview first.</summary>
    public bool PolicyEnabled { get; set; }

    /// <summary>Gets or sets how many days ago an item must have been added to be archived by the policy.</summary>
    public int PolicyMinAgeDays { get; set; } = 90;

    /// <summary>Gets or sets how many days nobody must have played it (or read it from the archive).</summary>
    public int PolicyUnplayedDays { get; set; } = 60;

    /// <summary>Gets or sets the mode: <c>all</c> archives every candidate, <c>untilFree</c> the oldest ones until STS has <see cref="PolicyTargetFreePercent"/> free.</summary>
    public string PolicyMode { get; set; } = "all";

    /// <summary>Gets or sets the free space (percent of the volume) that the <c>untilFree</c> mode aims for on STS.</summary>
    public int PolicyTargetFreePercent { get; set; } = 20;
}
