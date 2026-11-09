using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Trailers;

/// <summary>Nightly: updates yt-dlp, queues the movies and series still missing a trailer, removes trailers of titles gone.</summary>
public class TrailersTask : IScheduledTask
{
    private readonly TrailerService _service;
    private readonly TrailerFetcher _fetcher;
    private readonly TrailerStore _store;
    private readonly ILogger<TrailersTask> _logger;

    /// <summary>Initializes a new instance of the <see cref="TrailersTask"/> class.</summary>
    /// <param name="service">The trailer service.</param>
    /// <param name="fetcher">The fetcher.</param>
    /// <param name="store">The store.</param>
    /// <param name="logger">The logger.</param>
    public TrailersTask(TrailerService service, TrailerFetcher fetcher, TrailerStore store, ILogger<TrailersTask> logger)
    {
        _service = service;
        _fetcher = fetcher;
        _store = store;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Download preview trailers";

    /// <inheritdoc />
    public string Key => "JellyboostTrailers";

    /// <inheritdoc />
    public string Description => "Keeps a small copy of the YouTube trailer of each movie and series, played when the pointer rests on its card.";

    /// <inheritdoc />
    public string Category => "Jellyboost";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!_store.Settings.Enabled)
        {
            _logger.LogDebug("Preview trailers are off");
            progress.Report(100);
            return;
        }

        await _fetcher.UpdateYtDlpAsync(cancellationToken).ConfigureAwait(false);
        progress.Report(30);
        var (queued, removed) = _service.Reconcile();
        var (files, bytes) = _store.Usage();
        _logger.LogInformation(
            "Preview trailers: {Queued} queued, {Removed} removed, {Files} stored ({Megabytes} MB)",
            queued,
            removed,
            files,
            bytes / (1024 * 1024));
        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(3.5).Ticks };
    }
}
