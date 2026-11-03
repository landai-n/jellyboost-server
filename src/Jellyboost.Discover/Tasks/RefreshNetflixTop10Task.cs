using Jellyboost.Discover.Feeds;
using MediaBrowser.Model.Tasks;

namespace Jellyboost.Discover.Tasks;

public class RefreshNetflixTop10Task : IScheduledTask
{
    private readonly NetflixTop10Service _service;

    public RefreshNetflixTop10Task(NetflixTop10Service service)
    {
        _service = service;
    }

    public string Name => "Refresh Netflix Top 10";

    public string Key => "DiscoverNetflixTop10";

    public string Description => "Downloads Netflix's official weekly Top 10 for the configured region and matches it to TMDB.";

    public string Category => "Jellyboost";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _service.RefreshAsync(progress, cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger };
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks };
    }
}
