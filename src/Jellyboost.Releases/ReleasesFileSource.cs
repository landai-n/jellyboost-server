using Jellyboost.Archive;
using Jellyboost.Archive.Grab;
using Jellyboost.Data.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyboost.Releases;

/// <summary>A media file of an item, as jellyboost-grab must see it.</summary>
/// <param name="ItemId">The library item the file belongs to.</param>
/// <param name="Title">The title of the item.</param>
/// <param name="StsPath">The library (STS) path of the file: where it lives, or where it will be restored. Never an archive path.</param>
/// <param name="Archived">Whether the file is served from the archive right now.</param>
/// <param name="Snapshot">The jellyboost-grab snapshot recorded when the file was archived, if any.</param>
public sealed record ReleasesFile(Guid ItemId, string Title, string StsPath, bool Archived, GrabSnapshot? Snapshot);

/// <summary>Resolves the media files of a library item.</summary>
public interface IReleasesFileSource
{
    /// <summary>Gets the files of a movie, episode, season or series.</summary>
    /// <param name="itemId">The library item id.</param>
    /// <returns>The files (possibly none), or null when the item does not exist or has no files of its own (not a movie, series, season or episode).</returns>
    IReadOnlyList<ReleasesFile>? Resolve(Guid itemId);
}

/// <summary>
/// Files from the library and the archive inventory (<c>storage_tier</c>). An archived file is reported at its STS path and
/// carries the jellyboost-grab snapshot taken before it was archived; the LTS path is never read here, let alone handed on.
/// </summary>
public sealed class InventoryReleasesFileSource : IReleasesFileSource
{
    private readonly ILibraryManager _library;
    private readonly ArchiveRequestPlanner _planner;
    private readonly ArchiveInventory _inventory;

    /// <summary>Initializes a new instance of the <see cref="InventoryReleasesFileSource"/> class.</summary>
    /// <param name="library">The library manager.</param>
    /// <param name="planner">The planner that expands an item to its files.</param>
    /// <param name="inventory">The archive inventory.</param>
    public InventoryReleasesFileSource(ILibraryManager library, ArchiveRequestPlanner planner, ArchiveInventory inventory)
    {
        _library = library;
        _planner = planner;
        _inventory = inventory;
    }

    /// <inheritdoc />
    public IReadOnlyList<ReleasesFile>? Resolve(Guid itemId)
    {
        var item = _library.GetItemById(itemId);
        if (item is null || !ArchiveRequestPlanner.IsSupported(item))
        {
            return null;
        }

        var files = new List<ReleasesFile>();
        foreach (var planned in _planner.Expand(item))
        {
            var row = _inventory.GetByFile(planned.FileId) ?? _inventory.GetByItem(planned.ItemId);
            var archived = row?.ServedFromLts == true;

            // with a row the STS path is the inventory's; the item's own path then points at LTS while the file is archived
            var path = row is not null && !string.IsNullOrEmpty(row.StsPath) ? row.StsPath : _library.GetItemById(planned.ItemId)?.Path;
            if (string.IsNullOrEmpty(path) || _inventory.IsArchivedPath(path))
            {
                continue;
            }

            files.Add(new ReleasesFile(planned.ItemId, planned.Title, path, archived, archived ? GrabSnapshotJson.Deserialize(row!.ArrSnapshot) : null));
        }

        return files;
    }
}
