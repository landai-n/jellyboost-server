using Jellyboost.Trailers.Configuration;

namespace Jellyboost.Trailers;

/// <summary>The preview trailers as configured, with nonsense clamped to safe values.</summary>
/// <param name="Enabled">Whether trailers are downloaded.</param>
/// <param name="Height">Stored height in pixels.</param>
/// <param name="Directory">Where trailers are stored.</param>
/// <param name="YtDlpPath">The yt-dlp configured, or empty.</param>
/// <param name="UpdateYtDlp">Whether the nightly task updates yt-dlp.</param>
/// <param name="MaxDuration">The longest video taken.</param>
/// <param name="Retry">How long to wait before trying a failed trailer again.</param>
public sealed record TrailerSettings(bool Enabled, int Height, string Directory, string YtDlpPath, bool UpdateYtDlp, TimeSpan MaxDuration, TimeSpan Retry)
{
    /// <summary>Maps the named configuration.</summary>
    /// <param name="config">The configuration.</param>
    /// <param name="dataPath">The server's data folder (default location).</param>
    /// <returns>The settings.</returns>
    public static TrailerSettings From(JellyboostTrailersConfiguration config, string dataPath)
    {
        var dir = string.IsNullOrWhiteSpace(config.Directory) ? Path.Combine(dataPath, "jellyboost", "trailers") : config.Directory.Trim();
        return new TrailerSettings(
            config.Enabled,
            // even heights only (H.264 4:2:0)
            Math.Clamp(config.Height, 240, 1080) / 2 * 2,
            dir,
            config.YtDlpPath?.Trim() ?? string.Empty,
            config.UpdateYtDlp,
            TimeSpan.FromSeconds(Math.Clamp(config.MaxDurationSeconds, 30, 3600)),
            TimeSpan.FromDays(Math.Clamp(config.RetryDays, 1, 365)));
    }
}
