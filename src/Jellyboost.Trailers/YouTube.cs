using System.Text.RegularExpressions;
using MediaBrowser.Model.Entities;

namespace Jellyboost.Trailers;

/// <summary>YouTube links of remote trailers.</summary>
public static partial class YouTube
{
    /// <summary>The video id of a YouTube link (watch, youtu.be, embed, shorts), else null.</summary>
    /// <param name="url">The link.</param>
    /// <returns>The 11-character id, or null.</returns>
    public static string? VideoId(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var m = VideoIdRegex().Match(url);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>The first YouTube trailer of an item: the one the web client previews when there is no stored file.</summary>
    /// <param name="trailers">The item's remote trailers.</param>
    /// <returns>The video id, or null.</returns>
    public static string? FirstVideoId(IEnumerable<MediaUrl>? trailers)
        => trailers?.Select(t => VideoId(t.Url)).FirstOrDefault(id => id is not null);

    /// <summary>Every YouTube trailer of an item, in order, without repeats: the next one is tried when one cannot be had.</summary>
    /// <param name="trailers">The item's remote trailers.</param>
    /// <returns>The video ids.</returns>
    public static IReadOnlyList<string> VideoIds(IEnumerable<MediaUrl>? trailers)
        => trailers?.Select(t => VideoId(t.Url)).OfType<string>().Distinct(StringComparer.Ordinal).ToList() ?? new List<string>();

    /// <summary>The watch URL of a video.</summary>
    /// <param name="videoId">The video id.</param>
    /// <returns>The URL.</returns>
    public static string WatchUrl(string videoId) => "https://www.youtube.com/watch?v=" + videoId;

    [GeneratedRegex(@"(?:youtube(?:-nocookie)?\.com/(?:watch\?(?:.*&)?v=|embed/|shorts/|v/)|youtu\.be/)([\w-]{11})", RegexOptions.IgnoreCase)]
    private static partial Regex VideoIdRegex();
}
