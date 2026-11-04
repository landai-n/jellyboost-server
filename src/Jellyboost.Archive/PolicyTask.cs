using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>The nightly run of the automatic archiving policy. Does nothing while the policy is off (its default).</summary>
public class PolicyTask : IScheduledTask
{
    private readonly ArchivePolicy _policy;
    private readonly ILogger<PolicyTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PolicyTask"/> class.
    /// </summary>
    /// <param name="policy">The policy.</param>
    /// <param name="logger">The logger.</param>
    public PolicyTask(ArchivePolicy policy, ILogger<PolicyTask> logger)
    {
        _policy = policy;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Archive idle media";

    /// <inheritdoc />
    public string Key => "JellyboostArchivePolicy";

    /// <inheritdoc />
    public string Description => "Moves movies and seasons nobody has played or is waiting for to the archive disk, when the archiving policy is enabled.";

    /// <inheritdoc />
    public string Category => "Jellyboost";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var result = await _policy.RunAsync(cancellationToken).ConfigureAwait(false);
        if (!result.Ran)
        {
            _logger.LogDebug("The archiving policy is off; nothing to do");
        }

        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(3).Ticks };
    }
}
