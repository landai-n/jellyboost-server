using Jellyboost.Prune.Configuration;

namespace Jellyboost.Prune;

/// <summary>The automatic pruning as configured, with nonsense clamped to safe values.</summary>
/// <param name="Enabled">Whether the nightly task announces and prunes.</param>
/// <param name="LowPercent">Announcing starts when total free space drops under this.</param>
/// <param name="TargetPercent">Announced titles bring total free space back to this.</param>
/// <param name="NoticeDays">Days between announcement and deletion.</param>
/// <param name="MinAgeDays">A title must have been added more than this many days ago.</param>
/// <param name="MaxTitles">Titles per 24 hours without confirmation.</param>
/// <param name="MaxBytes">Bytes per 24 hours without confirmation.</param>
public sealed record PruneSettings(bool Enabled, int LowPercent, int TargetPercent, int NoticeDays, int MinAgeDays, int MaxTitles, long MaxBytes)
{
    /// <summary>Maps the named configuration (old files without the fields give the defaults).</summary>
    /// <param name="config">The configuration.</param>
    /// <returns>The settings.</returns>
    public static PruneSettings From(JellyboostPruneConfiguration config)
    {
        var low = Math.Clamp(config.LowFreePercent, 1, 90);
        var target = Math.Clamp(config.TargetFreePercent, low + 1, 95);
        return new PruneSettings(
            config.Enabled,
            low,
            target,
            Math.Clamp(config.NoticeDays, 1, 90),
            Math.Max(0, config.MinAgeDays),
            Math.Max(1, config.MaxTitlesPerNight),
            Math.Max(1, config.MaxGigabytesPerNight) * 1024L * 1024 * 1024);
    }
}
