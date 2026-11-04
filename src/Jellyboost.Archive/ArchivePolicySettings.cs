using Jellyboost.Archive.Configuration;

namespace Jellyboost.Archive;

/// <summary>
/// The automatic archiving policy as configured. Unlike <see cref="ArchiveOptions"/> it is read from the named configuration
/// on every run, so changes made in the dashboard apply without a restart.
/// </summary>
/// <param name="Enabled">Whether the nightly task archives by itself (off by default).</param>
/// <param name="MinAgeDays">An item must have been added more than this many days ago.</param>
/// <param name="UnplayedDays">Nobody must have played (or read from the archive) it for this many days.</param>
/// <param name="Mode"><see cref="ModeAll"/> or <see cref="ModeUntilFree"/>.</param>
/// <param name="TargetFreePercent">The free space to reach on STS in <see cref="ModeUntilFree"/> mode, in percent of the volume.</param>
public sealed record ArchivePolicySettings(bool Enabled, int MinAgeDays, int UnplayedDays, string Mode, int TargetFreePercent)
{
    /// <summary>Archive every candidate.</summary>
    public const string ModeAll = "all";

    /// <summary>Archive the oldest candidates until STS has the target free space.</summary>
    public const string ModeUntilFree = "untilFree";

    /// <summary>Gets a value indicating whether the mode is "until free".</summary>
    public bool UntilFree => Mode == ModeUntilFree;

    /// <summary>Maps the named configuration, clamping nonsense to safe values (old files without the fields give the defaults).</summary>
    /// <param name="config">The configuration.</param>
    /// <returns>The settings.</returns>
    public static ArchivePolicySettings From(JellyboostArchiveConfiguration config) => new(
        config.PolicyEnabled,
        Math.Max(0, config.PolicyMinAgeDays),
        Math.Max(0, config.PolicyUnplayedDays),
        string.Equals(config.PolicyMode, ModeUntilFree, StringComparison.OrdinalIgnoreCase) ? ModeUntilFree : ModeAll,
        Math.Clamp(config.PolicyTargetFreePercent, 1, 99));
}
