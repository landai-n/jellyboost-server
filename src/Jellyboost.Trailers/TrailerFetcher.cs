using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Trailers;

/// <summary>Downloads one YouTube trailer and stores it at preview size.</summary>
public class TrailerFetcher
{
    /// <summary>yt-dlp in the image (Dockerfile).</summary>
    public const string ImageYtDlp = "/usr/local/bin/yt-dlp";

    private static readonly TimeSpan _downloadTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan _encodeTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan _updateTimeout = TimeSpan.FromMinutes(3);

    private readonly TrailerStore _store;
    private readonly IMediaEncoder _encoder;
    private readonly ProcessRunner _runner;
    private readonly ILogger<TrailerFetcher> _logger;

    /// <summary>Initializes a new instance of the <see cref="TrailerFetcher"/> class.</summary>
    /// <param name="store">The trailer store.</param>
    /// <param name="encoder">The media encoder (the server's ffmpeg).</param>
    /// <param name="runner">The command runner.</param>
    /// <param name="logger">The logger.</param>
    public TrailerFetcher(TrailerStore store, IMediaEncoder encoder, ProcessRunner runner, ILogger<TrailerFetcher> logger)
    {
        _store = store;
        _encoder = encoder;
        _runner = runner;
        _logger = logger;
    }

    private string DataCopy => Path.Combine(_store.DataPath, "jellyboost", "bin", "yt-dlp");

    /// <summary>The yt-dlp to run: the configured one, else the updatable copy, else the image's, else the one on PATH.</summary>
    /// <returns>Its path.</returns>
    public string YtDlp()
    {
        var configured = _store.Settings.YtDlpPath;
        if (!string.IsNullOrEmpty(configured))
        {
            return configured;
        }

        if (File.Exists(DataCopy))
        {
            return DataCopy;
        }

        return File.Exists(ImageYtDlp) ? ImageYtDlp : "yt-dlp";
    }

    /// <summary>
    /// Brings the data folder's copy of yt-dlp up to date (YouTube changes break older versions within weeks; releases of the
    /// image are not that frequent). Does nothing when a yt-dlp is configured or the image has none. Never throws.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task UpdateYtDlpAsync(CancellationToken cancellationToken)
    {
        if (!_store.Settings.UpdateYtDlp || !string.IsNullOrEmpty(_store.Settings.YtDlpPath) || !File.Exists(ImageYtDlp))
        {
            return;
        }

        try
        {
            if (!File.Exists(DataCopy))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DataCopy)!);
                File.Copy(ImageYtDlp, DataCopy, true);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(DataCopy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
            }

            var result = await _runner.RunAsync(DataCopy, new[] { "--update-to", "stable" }, _updateTimeout, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("yt-dlp update: {Output}", (result.Output + result.Error).Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Updating yt-dlp failed; keeping the current one");
        }
    }

    /// <summary>Downloads a trailer and stores it for an item, recording the outcome either way.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="videoId">The YouTube video.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether a trailer was stored.</returns>
    public virtual async Task<bool> FetchAsync(Guid itemId, string videoId, CancellationToken cancellationToken)
    {
        var settings = _store.Settings;
        string? scratch = null;
        try
        {
            scratch = _store.ScratchFolder(itemId);
            var download = await _runner.RunAsync(
                YtDlp(),
                TrailerCommands.Download(videoId, Path.Combine(scratch, "source"), _encoder.EncoderPath, settings.MaxDuration),
                _downloadTimeout,
                cancellationToken).ConfigureAwait(false);
            var source = download.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault(File.Exists)
                ?? Directory.EnumerateFiles(scratch, "source.*").FirstOrDefault();
            if (download.ExitCode != 0 || source is null)
            {
                var reason = download.ExitCode != 0 ? LastLine(download.Error) : "skipped (longer than the limit, or live)";
                return Fail(itemId, videoId, reason);
            }

            var encoded = Path.Combine(scratch, "trailer.mp4");
            var encode = await _runner.RunAsync(_encoder.EncoderPath, TrailerCommands.Encode(source, encoded, settings.Height), _encodeTimeout, cancellationToken).ConfigureAwait(false);
            if (encode.ExitCode != 0 || !File.Exists(encoded))
            {
                return Fail(itemId, videoId, "encoding failed: " + LastLine(encode.Error));
            }

            var path = _store.VideoPath(itemId, videoId);
            File.Move(encoded, path, true);
            _store.Record(itemId, new TrailerRecord(videoId, true, DateTime.UtcNow));
            _logger.LogInformation("Stored the trailer of {Item} ({Video}, {Size} kB)", itemId, videoId, new FileInfo(path).Length / 1024);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Fetching the trailer of {Item} ({Video}) failed", itemId, videoId);
            return Fail(itemId, videoId, ex.Message);
        }
        finally
        {
            if (scratch is not null)
            {
                try
                {
                    Directory.Delete(scratch, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // removed with the next download of this item
                }
            }
        }
    }

    private bool Fail(Guid itemId, string videoId, string reason)
    {
        _logger.LogInformation("No trailer stored for {Item} ({Video}): {Reason}", itemId, videoId, reason);
        _store.Record(itemId, new TrailerRecord(videoId, false, DateTime.UtcNow, reason));
        return false;
    }

    private static string LastLine(string text)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "no output";
}
