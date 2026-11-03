using Jellyboost.Discover.Feeds;
using MediaBrowser.Model.Tasks;

namespace Jellyboost.Discover.Tasks;

public class SnapshotCatalogsTask : IScheduledTask
{
    private readonly CatalogSnapshotService _service;

    public SnapshotCatalogsTask(CatalogSnapshotService service)
    {
        _service = service;
    }

    public string Name => "Snapshot streaming catalogues";

    public string Key => "DiscoverSnapshotCatalogs";

    public string Description => "Records which titles each streaming service offers, to detect recent arrivals (\"Recently added\" rows).";

    public string Category => "Jellyboost";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _service.SnapshotAsync(progress, force: false, cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // at startup too, so the first baseline exists right after install; it is skipped if today's run is done
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger };
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(5).Ticks };
    }
}
