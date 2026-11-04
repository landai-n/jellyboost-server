using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Prune;

/// <summary>The nightly run of the automatic pruning, after the archiving policy. Does nothing while pruning is off (its default).</summary>
public class PruneTask : IScheduledTask
{
    private readonly PruneService _service;
    private readonly ILogger<PruneTask> _logger;

    /// <summary>Initializes a new instance of the <see cref="PruneTask"/> class.</summary>
    /// <param name="service">The pruning service.</param>
    /// <param name="logger">The logger.</param>
    public PruneTask(PruneService service, ILogger<PruneTask> logger)
    {
        _service = service;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Remove titles leaving Jellyboost soon";

    /// <inheritdoc />
    public string Key => "JellyboostPrune";

    /// <inheritdoc />
    public string Description => "When storage runs low, announces the oldest titles nobody watches and deletes them after the notice period, when automatic pruning is enabled.";

    /// <inheritdoc />
    public string Category => "Jellyboost";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var result = await _service.RunAsync(false, cancellationToken).ConfigureAwait(false);
        if (!result.Ran)
        {
            _logger.LogDebug("Automatic pruning is off; nothing to do");
        }
        else if (result.Blocked is not null)
        {
            _logger.LogInformation("Automatic pruning did nothing: {Reason}", result.Blocked);
        }

        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks };
    }
}
