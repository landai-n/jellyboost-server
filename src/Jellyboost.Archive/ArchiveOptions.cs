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
        };
    }
}
