using System.Globalization;
using Jellyboost.Data.Entities;

namespace Jellyboost.Archive;

public sealed partial class ArchivePolicy
{
    /// <summary>
    /// Keeps what fits on the archive disk: its free space (a statfs; no archive file is read) minus the safety margin minus what
    /// the archive jobs already queued or running still have to copy. Units are taken oldest first until the budget is used; one
    /// that does not fit is excluded as <c>lts-full</c> (detail <c>needed/available</c> in bytes) and smaller ones after it may still fit.
    /// </summary>
    private List<Work> FitLtsBudget(List<Work> selected, IReadOnlyList<ArchiveJob> activeJobs, List<PolicyUnit> excluded)
    {
        if (selected.Count == 0 || !_inventory.IsEnabled)
        {
            return selected;
        }

        var free = _disk.GetFreeBytes(_inventory.LtsPrefix);
        if (free == long.MaxValue)
        {
            excluded.AddRange(selected.Select(w => ToUnit(w.Unit, [], 0, "lts-space-unknown", null)));
            return [];
        }

        var inflight = activeJobs.Where(j => j.Kind == ArchiveJob.KindArchive).Sum(j => Math.Max(0, j.BytesTotal - j.BytesDone));
        var budget = Math.Max(0, free - _options.LtsFreeSpaceMarginBytes - inflight);
        var fitting = new List<Work>();
        foreach (var work in selected.OrderBy(w => w.Unit.AddedAt).ThenBy(w => w.Unit.Title, StringComparer.Ordinal))
        {
            if (work.Bytes > budget)
            {
                var detail = work.Bytes.ToString(CultureInfo.InvariantCulture) + "/" + budget.ToString(CultureInfo.InvariantCulture);
                excluded.Add(ToUnit(work.Unit, [], work.Bytes, "lts-full", detail));
                continue;
            }

            budget -= work.Bytes;
            fitting.Add(work);
        }

        return fitting;
    }
}
