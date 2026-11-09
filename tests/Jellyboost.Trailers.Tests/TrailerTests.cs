using Jellyboost.Trailers;
using Jellyboost.Trailers.Configuration;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyboost.Trailers.Tests;

public class YouTubeTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?feature=x&v=dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://youtube.com/shorts/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://vimeo.com/123", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void VideoId(string? url, string? expected)
        => Assert.Equal(expected, YouTube.VideoId(url));

    [Fact]
    public void VideoIdsKeepTheOrderWithoutRepeats()
    {
        var trailers = new[]
        {
            new MediaUrl { Url = "https://vimeo.com/1" },
            new MediaUrl { Url = "https://www.youtube.com/watch?v=bbbbbbbbbbb" },
            new MediaUrl { Url = "https://youtu.be/aaaaaaaaaaa" },
            new MediaUrl { Url = "https://www.youtube.com/watch?v=bbbbbbbbbbb" },
        };
        Assert.Equal(new[] { "bbbbbbbbbbb", "aaaaaaaaaaa" }, YouTube.VideoIds(trailers));
        Assert.Empty(YouTube.VideoIds(null));
    }

    [Fact]
    public void FirstVideoIdSkipsOtherSites()
    {
        var trailers = new[] { new MediaUrl { Url = "https://vimeo.com/1" }, new MediaUrl { Url = "https://youtu.be/abcdefghijk" } };
        Assert.Equal("abcdefghijk", YouTube.FirstVideoId(trailers));
        Assert.Null(YouTube.FirstVideoId(Array.Empty<MediaUrl>()));
        Assert.Null(YouTube.FirstVideoId(null));
    }
}

public class TrailerCommandsTests
{
    [Fact]
    public void DownloadTakesH264UpTo720pAndSkipsLongVideos()
    {
        var args = TrailerCommands.Download("abcdefghijk", "/w/source", "/usr/lib/jellyfin-ffmpeg/ffmpeg", TimeSpan.FromMinutes(7));
        Assert.Contains("bv*[height<=720][vcodec^=avc1]+ba[ext=m4a]/bv*[height<=720]+ba/b[height<=720]/b", args);
        Assert.Contains("duration <= 420 & !is_live", args);
        Assert.Equal("/w/source.%(ext)s", args[args.ToList().IndexOf("-o") + 1]);
        Assert.Equal("/usr/lib/jellyfin-ffmpeg/ffmpeg", args[args.ToList().IndexOf("--ffmpeg-location") + 1]);
        Assert.Equal("--", args[^2]);
        Assert.Equal("https://www.youtube.com/watch?v=abcdefghijk", args[^1]);
    }

    [Fact]
    public void EncodeScalesDownOnlyAndStartsFast()
    {
        var args = TrailerCommands.Encode("/w/source.mkv", "/w/trailer.mp4", 576);
        Assert.Equal("scale=w=-2:h='min(576,ih)':flags=lanczos,format=yuv420p", args[args.ToList().IndexOf("-vf") + 1]);
        Assert.Contains("+faststart", args);
        Assert.Contains("libx264", args);
        Assert.Equal("/w/trailer.mp4", args[^1]);
    }
}

public class TrailerSettingsTests
{
    [Fact]
    public void DefaultsStoreInTheDataFolderAt576p()
    {
        var s = TrailerSettings.From(new JellyboostTrailersConfiguration(), "/config/data");
        Assert.True(s.Enabled);
        Assert.Equal(576, s.Height);
        Assert.Equal(Path.Combine("/config/data", "jellyboost", "trailers"), s.Directory);
        Assert.Equal(TimeSpan.FromSeconds(420), s.MaxDuration);
        Assert.Equal(TimeSpan.FromDays(7), s.Retry);
    }

    [Fact]
    public void ClampsNonsense()
    {
        var s = TrailerSettings.From(new JellyboostTrailersConfiguration { Height = 577, MaxDurationSeconds = 1, RetryDays = 0, Directory = " /t " }, "/d");
        Assert.Equal(576, s.Height);
        Assert.Equal(TimeSpan.FromSeconds(30), s.MaxDuration);
        Assert.Equal(TimeSpan.FromDays(1), s.Retry);
        Assert.Equal("/t", s.Directory);
    }
}
