using Jellyboost.Archive.Configuration;

namespace Jellyboost.Archive;

/// <summary>The effective settings of the archive, fixed for the life of the process.</summary>
public sealed class ArchiveOptions
{
    /// <summary>Environment variable holding the LTS root; it overrides the named configuration and enables archiving.</summary>
    public const string LtsRootVariable = "JELLYBOOST_LTS_ROOT";

    /// <summary>
    /// Gets or sets the LTS root. Null or empty disables the archive: the hooks then answer "not archived" and the server
    /// behaves like stock Jellyfin.
    /// </summary>
    public string? LtsRoot { get; set; }

    /// <summary>Gets or sets the mover rate in bytes per second while a reader streams (0 = unthrottled).</summary>
    public long ThrottleWhileStreamingBytesPerSecond { get; set; } = 20L * 1024 * 1024;

    /// <summary>Gets or sets the free space to keep on STS, in bytes.</summary>
    public long StsFreeSpaceMarginBytes { get; set; } = 20L * 1024 * 1024 * 1024;

    /// <summary>Gets or sets the free space to keep on LTS, in bytes.</summary>
    public long LtsFreeSpaceMarginBytes { get; set; } = 1L * 1024 * 1024 * 1024;

    /// <summary>Gets or sets the size of one copy step; also the granularity of progress, throttling and cancellation.</summary>
    public int CopyBufferBytes { get; set; } = 1024 * 1024;

    /// <summary>Gets or sets how many times a failing job is retried (with back-off) before it is marked failed.</summary>
    public int MaxAttempts { get; set; } = 4;

    /// <summary>Gets or sets the first retry delay; it doubles with each attempt.</summary>
    public TimeSpan RetryBackoff { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets how long a job deferred for lack of space waits before it is looked at again.</summary>
    public TimeSpan DeferralDelay { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets or sets how often the mover looks for work when nothing wakes it.</summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets or sets how long to wait before retrying jellyboost-grab work that was skipped because the service was down.</summary>
    public TimeSpan GrabRetryInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets how long LTS counts as awake after its last read or write.</summary>
    public TimeSpan LtsAwakeWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets the first hour (local time, 0-23) of the daily window in which deferred LTS deletes may run regardless; -1 = no window.</summary>
    public int LtsDeleteWindowStartHour { get; set; } = -1;

    /// <summary>Gets or sets the hour at which that window ends (exclusive).</summary>
    public int LtsDeleteWindowEndHour { get; set; } = -1;

    /// <summary>Gets or sets how many bytes a prewarm reads.</summary>
    public long PrewarmBytes { get; set; } = 4L * 1024 * 1024;

    /// <summary>Gets or sets how long the same file is not prewarmed again.</summary>
    public TimeSpan PrewarmDebounce { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets a value indicating whether an intro request warms up the title behind it.</summary>
    public bool PrerollWarmupEnabled { get; set; } = true;

    /// <summary>Gets or sets how many bytes of an STS file the warm-up reads (0 = none).</summary>
    public long PrerollStsHeadBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>Gets or sets a value indicating whether the warm-up extracts embedded text subtitles of STS titles.</summary>
    public bool PrerollExtractSubtitles { get; set; } = true;

    /// <summary>Gets or sets how long a repeated intro request for the same user and item is ignored.</summary>
    public TimeSpan PrerollDebounce { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets or sets how many warm-ups run at the same time (more wait, then run).</summary>
    public int PrerollMaxParallel { get; set; } = 2;

    /// <summary>Gets or sets the longest a warm-up may run.</summary>
    public TimeSpan PrerollMaxDuration { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets or sets the age after which the leak sweep drops a transcode reader no session explains.</summary>
    public TimeSpan ReaderLeakAge { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets or sets how often the maintenance pass re-checks the inventory against the library disk (stale rows of upgraded files).</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Gets a value indicating whether the archive is configured.</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(LtsRoot);

    /// <summary>Resolves the effective options.</summary>
    /// <param name="config">The named configuration.</param>
    /// <param name="envLtsRoot">The value of <see cref="LtsRootVariable"/>.</param>
    /// <returns>The options.</returns>
    public static ArchiveOptions From(JellyboostArchiveConfiguration config, string? envLtsRoot)
    {
        var root = !string.IsNullOrWhiteSpace(envLtsRoot) ? envLtsRoot : (config.Enabled ? config.LtsRoot : null);
        return new ArchiveOptions
        {
            LtsRoot = string.IsNullOrWhiteSpace(root) ? null : root,
            ThrottleWhileStreamingBytesPerSecond = Math.Max(0, config.ThrottleWhileStreamingMBps) * 1024L * 1024,
            StsFreeSpaceMarginBytes = Math.Max(0, config.StsFreeSpaceMarginGB) * 1024L * 1024 * 1024,
            LtsDeleteWindowStartHour = config.LtsDeleteWindowStartHour,
            LtsDeleteWindowEndHour = config.LtsDeleteWindowEndHour,
            PrewarmBytes = Math.Max(0, config.PrewarmMB) * 1024L * 1024,
            PrerollWarmupEnabled = config.PrerollWarmupEnabled,
            PrerollStsHeadBytes = Math.Max(0, config.PrerollStsHeadMB) * 1024L * 1024,
            PrerollExtractSubtitles = config.PrerollExtractSubtitles,
        };
    }
}
