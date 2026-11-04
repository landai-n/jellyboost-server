using Jellyboost.Archive;
using MediaBrowser.Controller.Library;

namespace Jellyboost.Prune;

/// <summary>Free and total space of the library disks and the archive disk together.</summary>
/// <param name="TotalBytes">Total size of the distinct volumes.</param>
/// <param name="FreeBytes">Their free space.</param>
/// <param name="Known">False when a volume could not be read: nothing is planned then.</param>
public sealed record PruneSpace(long TotalBytes, long FreeBytes, bool Known)
{
    /// <summary>Gets the free space in percent of the total, 100 when unknown.</summary>
    public double FreePercent => TotalBytes <= 0 ? 100 : FreeBytes * 100.0 / TotalBytes;
}

/// <summary>Reads the free space of STS and LTS. Asks the file system for volume numbers only (statfs); never reads a file on LTS.</summary>
public sealed class PruneSpaceReader
{
    private readonly ILibraryManager _libraryManager;
    private readonly ArchiveInventory _inventory;
    private readonly IArchiveDiskInfo _disk;

    /// <summary>Initializes a new instance of the <see cref="PruneSpaceReader"/> class.</summary>
    /// <param name="libraryManager">The library manager (the library folders are STS).</param>
    /// <param name="inventory">The inventory (knows the LTS root).</param>
    /// <param name="disk">The disk info.</param>
    public PruneSpaceReader(ILibraryManager libraryManager, ArchiveInventory inventory, IArchiveDiskInfo disk)
    {
        _libraryManager = libraryManager;
        _inventory = inventory;
        _disk = disk;
    }

    /// <summary>Reads the space of every distinct volume once (library folders sharing a disk, or STS sharing one with LTS, count once).</summary>
    /// <returns>The sums.</returns>
    public PruneSpace Read()
    {
        var paths = _libraryManager.GetVirtualFolders().SelectMany(f => f.Locations ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (_inventory.IsEnabled && _inventory.Options.LtsRoot is { Length: > 0 } lts)
        {
            paths.Add(lts);
        }

        long total = 0;
        long free = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (!seen.Add(_disk.GetVolumeId(path)))
            {
                continue;
            }

            var t = _disk.GetTotalBytes(path);
            var f = _disk.GetFreeBytes(path);
            if (t <= 0 || f == long.MaxValue)
            {
                return new PruneSpace(0, 0, false);
            }

            total += t;
            free += Math.Min(f, t);
        }

        return new PruneSpace(total, free, total > 0);
    }
}
