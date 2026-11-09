using System.Globalization;

namespace Jellyboost.Trailers;

/// <summary>The command lines that fetch and encode a trailer (pure, so they can be tested).</summary>
public static class TrailerCommands
{
    /// <summary>
    /// yt-dlp: the best H.264 up to 720p with its audio (720p is the smallest source above 576p; H.264 decodes cheapest), merged
    /// with the server's ffmpeg; videos longer than <paramref name="maxDuration"/> are skipped (nothing is written). Prints the
    /// path of the merged file.
    /// </summary>
    /// <param name="videoId">The YouTube video.</param>
    /// <param name="outputTemplate">Where to write, without extension (yt-dlp adds it).</param>
    /// <param name="ffmpegPath">The server's ffmpeg.</param>
    /// <param name="maxDuration">The longest video taken.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Download(string videoId, string outputTemplate, string ffmpegPath, TimeSpan maxDuration)
    {
        var args = new List<string>
        {
            "--no-playlist",
            "--no-progress",
            "--no-warnings",
            "--no-overwrites",
            "--no-part",
            "--no-mtime",
            "--retries", "3",
            "--socket-timeout", "30",
            "--match-filter", "duration <= " + ((int)maxDuration.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " & !is_live",
            "-f", "bv*[height<=720][vcodec^=avc1]+ba[ext=m4a]/bv*[height<=720]+ba/b[height<=720]/b",
            "--merge-output-format", "mkv",
            "-o", outputTemplate + ".%(ext)s",
            "--print", "after_move:filepath",
        };
        if (!string.IsNullOrEmpty(ffmpegPath))
        {
            args.Add("--ffmpeg-location");
            args.Add(ffmpegPath);
        }

        args.Add("--");
        args.Add(YouTube.WatchUrl(videoId));
        return args;
    }

    /// <summary>
    /// ffmpeg: H.264 at <paramref name="height"/> (never upscaled), stereo AAC, the index at the front so a browser starts playing
    /// from the first bytes; two threads, so a download never takes the server's CPU from people watching.
    /// </summary>
    /// <param name="input">The downloaded video.</param>
    /// <param name="output">The MP4 to write.</param>
    /// <param name="height">The target height.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Encode(string input, string output, int height)
    {
        var h = height.ToString(CultureInfo.InvariantCulture);
        return new[]
        {
            "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
            "-i", input,
            "-map", "0:v:0", "-map", "0:a:0?",
            "-vf", "scale=w=-2:h='min(" + h + ",ih)':flags=lanczos,format=yuv420p",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-profile:v", "high",
            "-c:a", "aac", "-b:a", "96k", "-ac", "2",
            "-sn", "-dn", "-map_metadata", "-1",
            "-movflags", "+faststart",
            "-threads", "2",
            "-f", "mp4", output,
        };
    }
}
