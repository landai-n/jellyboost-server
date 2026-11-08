using Jellyboost.Abstractions;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Languages.Playback;

/// <summary>
/// Counts the lines of embedded text subtitles, nightly, for the videos with several of them in one language and no current
/// count: next to a fuller track, a short one carries only the foreign lines (<see cref="TrackRules.ForcedByLines"/>). The
/// subtitles are extracted through Jellyfin's own subtitle cache, so playback reuses them. Archived files are never read.
/// </summary>
public class CountSubtitleLinesTask : IScheduledTask
{
    private readonly ILibraryManager _library;
    private readonly IMediaSourceManager _sources;
    private readonly ISubtitleEncoder _subtitles;
    private readonly SubtitleLines _lines;
    private readonly ILogger<CountSubtitleLinesTask> _logger;

    /// <summary>Initializes a new instance of the <see cref="CountSubtitleLinesTask"/> class.</summary>
    /// <param name="library">The library manager.</param>
    /// <param name="sources">The media sources.</param>
    /// <param name="subtitles">Jellyfin's subtitle extraction.</param>
    /// <param name="lines">The line counts.</param>
    /// <param name="logger">The logger.</param>
    public CountSubtitleLinesTask(ILibraryManager library, IMediaSourceManager sources, ISubtitleEncoder subtitles, SubtitleLines lines, ILogger<CountSubtitleLinesTask> logger)
    {
        _library = library;
        _sources = sources;
        _subtitles = subtitles;
        _lines = lines;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Count subtitle lines";

    /// <inheritdoc />
    public string Key => "JellyboostCountSubtitleLines";

    /// <inheritdoc />
    public string Description => "Counts the lines of videos' subtitles when a language has several, to tell full subtitles from forced ones.";

    /// <inheritdoc />
    public string Category => "Jellyboost";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var videos = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false,
            OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending)],
        });

        int counted = 0, failed = 0;
        for (var i = 0; i < videos.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var video = videos[i];
            try
            {
                if (await CountAsync(video, cancellationToken).ConfigureAwait(false))
                {
                    counted++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                _logger.LogWarning("Could not count the subtitle lines of {Name} ({Item}): {Message}", video.Name, video.Id, ex.Message);
            }

            progress.Report(100.0 * (i + 1) / videos.Count);
        }

        _logger.LogInformation("Counted the subtitle lines of {Counted} videos ({Failed} failed)", counted, failed);
        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks };
    }

    /// <summary>The embedded text subtitles worth counting: those of a language that has several.</summary>
    /// <param name="streams">The streams of a video.</param>
    /// <returns>The subtitles.</returns>
    internal static IReadOnlyList<MediaStream> Candidates(IEnumerable<MediaStream> streams)
        => streams.Where(s => s.Type == MediaStreamType.Subtitle && s.IsTextSubtitleStream && !s.IsExternal)
            .GroupBy(s => TrackRules.Code(s.Language))
            .Where(g => g.Count() > 1)
            .SelectMany(g => g)
            .ToList();

    /// <summary>The cues of an extracted subtitle: SRT and WebVTT timing lines, ASS/SSA dialogue lines.</summary>
    /// <param name="path">The subtitle file.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The count.</returns>
    internal static async Task<int> CountCuesAsync(string path, CancellationToken ct)
    {
        var ass = path.EndsWith(".ass", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ssa", StringComparison.OrdinalIgnoreCase);
        var n = 0;
        foreach (var line in await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false))
        {
            if (ass ? line.StartsWith("Dialogue:", StringComparison.Ordinal) : line.Contains("-->", StringComparison.Ordinal))
            {
                n++;
            }
        }

        return n;
    }

    private async Task<bool> CountAsync(BaseItem video, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(video.Path) || ArchiveGate.IsArchivedPath(video.Path) || !File.Exists(video.Path))
        {
            return false;
        }

        var modified = File.GetLastWriteTimeUtc(video.Path);
        if (_lines.IsCurrent(video.Id, modified))
        {
            return false;
        }

        var source = _sources.GetStaticMediaSources(video, false).FirstOrDefault();
        var candidates = source is null ? [] : Candidates(source.MediaStreams);
        if (candidates.Count == 0)
        {
            return false;
        }

        var lines = new Dictionary<int, int>();
        foreach (var stream in candidates)
        {
            var path = await _subtitles.GetSubtitleFilePath(stream, source!, ct).ConfigureAwait(false);
            if (File.Exists(path))
            {
                lines[stream.Index] = await CountCuesAsync(path, ct).ConfigureAwait(false);
            }
        }

        await _lines.SetAsync(video.Id, modified, lines, ct).ConfigureAwait(false);
        return true;
    }
}
