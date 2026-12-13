using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>One media file a request expands to.</summary>
/// <param name="FileId">The file id (the inventory's, or the primary item id for a file never moved).</param>
/// <param name="ItemId">The library item.</param>
/// <param name="Title">Display title.</param>
/// <param name="GroupId">The season (episodes) or primary movie (movie and its alternate versions).</param>
/// <param name="SortOrder">Play order within a series.</param>
/// <param name="SeriesId">The series if an episode.</param>
/// <param name="SeasonId">The season if an episode.</param>
public sealed record PlannedFile(Guid FileId, Guid ItemId, string Title, Guid? GroupId, int SortOrder, Guid? SeriesId, Guid? SeasonId);

/// <summary>What happened to one file of a request.</summary>
/// <param name="File">The file.</param>
/// <param name="Outcome">queued, merged, already-archived, already-on-sts, cancelled-archive.</param>
/// <param name="Job">The job responsible for the file, if any.</param>
public sealed record PlannedOutcome(PlannedFile File, string Outcome, ArchiveJob? Job);

/// <summary>Turns "archive/restore this movie, season or series" into one job per media file.</summary>
public sealed class ArchiveRequestPlanner
{
    private readonly ILibraryManager _libraryManager;
    private readonly ArchiveInventory _inventory;
    private readonly ArchiveJobStore _store;
    private readonly ILogger<ArchiveRequestPlanner> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveRequestPlanner"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="inventory">The inventory.</param>
    /// <param name="store">The job store.</param>
    /// <param name="logger">The logger.</param>
    public ArchiveRequestPlanner(ILibraryManager libraryManager, ArchiveInventory inventory, ArchiveJobStore store, ILogger<ArchiveRequestPlanner> logger)
    {
        _libraryManager = libraryManager;
        _inventory = inventory;
        _store = store;
        _logger = logger;
    }

    /// <summary>Gets a value indicating whether an item can be archived or restored (movie, video, episode, season, series).</summary>
    /// <param name="item">The item.</param>
    /// <returns>True when supported.</returns>
    public static bool IsSupported(BaseItem item) => item is Series or Season or Episode or Video;

    /// <summary>Expands an item to its media files.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The files, in play order; empty when the item is supported but has none.</returns>
    public IReadOnlyList<PlannedFile> Expand(BaseItem item)
    {
        switch (item)
        {
            case Episode episode:
                return FileOf(episode) is { } e ? [e] : [];
            case Season or Series:
                var episodes = ((Folder)item).GetRecursiveChildren(i => i is Episode ep && !ep.IsVirtualItem).OfType<Episode>()
                    .OrderBy(e => e.ParentIndexNumber ?? int.MaxValue).ThenBy(e => e.IndexNumber ?? int.MaxValue).ToList();
                return episodes.Select(FileOf).Where(f => f is not null).Select(f => f!).ToArray();
            case Video video:
                return VideoGroup(video);
            default:
                return [];
        }
    }

    /// <summary>Gets the files of an episode's season from that episode on, in play order.</summary>
    /// <param name="episode">The first episode.</param>
    /// <returns>The files.</returns>
    public IReadOnlyList<PlannedFile> ExpandSeasonFrom(Episode episode)
    {
        var season = _libraryManager.GetItemById(episode.SeasonId) as Season;
        if (season is null)
        {
            return FileOf(episode) is { } one ? [one] : [];
        }

        return season.GetRecursiveChildren(i => i is Episode ep && !ep.IsVirtualItem).OfType<Episode>()
            .Where(e => (e.IndexNumber ?? 0) >= (episode.IndexNumber ?? 0))
            .OrderBy(e => e.IndexNumber ?? int.MaxValue)
            .Select(FileOf).Where(f => f is not null).Select(f => f!).ToArray();
    }

    /// <summary>Gets the file of one item.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The file, or null if the item has no local file.</returns>
    public PlannedFile? FileOf(BaseItem item)
    {
        if (item is not Video || !item.IsFileProtocol || string.IsNullOrEmpty(item.Path) || item.IsVirtualItem)
        {
            return null;
        }

        var fileId = _inventory.GetByItem(item.Id)?.FileId ?? item.Id;
        if (item is Episode episode)
        {
            var order = ((episode.ParentIndexNumber ?? 0) * 10000) + (episode.IndexNumber ?? 0);
            return new PlannedFile(fileId, item.Id, TitleOf(item), episode.SeasonId == Guid.Empty ? null : episode.SeasonId, order, episode.SeriesId == Guid.Empty ? null : episode.SeriesId, episode.SeasonId == Guid.Empty ? null : episode.SeasonId);
        }

        return new PlannedFile(fileId, item.Id, TitleOf(item), null, 0, null, null);
    }

    /// <summary>Builds the description of a file never moved (or back on STS) that the mover needs to archive it.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The request, or null when the item is gone or not a local file.</returns>
    public ArchiveFileRequest? DescribeForArchive(Guid itemId)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is not Video || string.IsNullOrEmpty(item.Path))
        {
            return null;
        }

        var root = LibraryRootOf(item) ?? Path.GetDirectoryName(Path.GetDirectoryName(item.Path)) ?? Path.GetDirectoryName(item.Path)!;
        var episode = item as Episode;
        return new ArchiveFileRequest(
            item.Path,
            root,
            [item.Id],
            episode is { SeriesId: var sid } && sid != Guid.Empty ? sid : null,
            episode is { SeasonId: var seid } && seid != Guid.Empty ? seid : null);
    }

    /// <summary>Queues jobs for every file an item expands to.</summary>
    /// <param name="item">The item.</param>
    /// <param name="kind">archive or restore.</param>
    /// <param name="origin">manual, policy, favorite, prefetch or playback.</param>
    /// <param name="userId">The requesting user.</param>
    /// <param name="resolution">Conflict resolution given by an admin.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One outcome per file.</returns>
    public Task<IReadOnlyList<PlannedOutcome>> EnqueueAsync(BaseItem item, string kind, string origin, Guid? userId, string? resolution, CancellationToken cancellationToken)
        => EnqueueFilesAsync(Expand(item), kind, origin, userId, resolution, null, cancellationToken);

    /// <summary>Queues jobs for a list of files.</summary>
    /// <param name="files">The files.</param>
    /// <param name="kind">archive or restore.</param>
    /// <param name="origin">The origin.</param>
    /// <param name="userId">The requesting user.</param>
    /// <param name="resolution">Conflict resolution.</param>
    /// <param name="startPaused">Files whose job starts paused (being streamed).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One outcome per file.</returns>
    public async Task<IReadOnlyList<PlannedOutcome>> EnqueueFilesAsync(IReadOnlyList<PlannedFile> files, string kind, string origin, Guid? userId, string? resolution, ISet<Guid>? startPaused, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var outcomes = new List<PlannedOutcome>();
        var n = 0;
        foreach (var file in files)
        {
            var row = _inventory.GetByFile(file.FileId) ?? _inventory.GetByItem(file.ItemId);
            var tier = row?.Tier ?? StorageTier.Sts;
            if (kind == ArchiveJob.KindArchive && tier is StorageTier.Lts or StorageTier.LtsDraining)
            {
                outcomes.Add(new PlannedOutcome(file, "already-archived", null));
                continue;
            }

            if (kind == ArchiveJob.KindRestore && tier is StorageTier.Sts or StorageTier.StsDraining)
            {
                outcomes.Add(new PlannedOutcome(file, "already-on-sts", null));
                continue;
            }

            if (kind == ArchiveJob.KindRestore && tier == StorageTier.Archiving)
            {
                // the file is still served from STS: restoring means not archiving it
                await _store.CancelWhereAsync(j => j.FileId == file.FileId && j.Kind == ArchiveJob.KindArchive, "Restore requested while archiving", cancellationToken).ConfigureAwait(false);
                outcomes.Add(new PlannedOutcome(file, "cancelled-archive", null));
                continue;
            }

            var result = await _store.EnqueueAsync(
                new NewArchiveJob(kind, file.FileId, file.ItemId, file.Title, origin)
                {
                    RequestId = requestId,
                    GroupId = file.GroupId ?? GroupOfMovie(file),
                    SortOrder = n++,
                    UserId = userId,
                    Resolution = resolution,
                    StartPaused = startPaused?.Contains(file.FileId) == true,
                    Bytes = row?.Bytes is > 0 and var known ? known : _libraryManager.GetItemById(file.ItemId)?.Size ?? 0, // database only: the policy budgets LTS space with it
                },
                cancellationToken).ConfigureAwait(false);
            outcomes.Add(new PlannedOutcome(file, result.Kind == EnqueueKind.Created ? "queued" : "merged", result.Job));
        }

        _logger.LogInformation("{Kind} request ({Origin}): {Files} file(s), {Queued} queued", kind, origin, files.Count, outcomes.Count(o => o.Job is not null));
        return outcomes;
    }

    private static Guid? GroupOfMovie(PlannedFile file) => file.GroupId;

    private static string TitleOf(BaseItem item)
    {
        if (item is Episode e)
        {
            return $"{e.SeriesName} S{e.ParentIndexNumber:00}E{e.IndexNumber:00} {e.Name}".Trim();
        }

        return item.Name;
    }

    private IReadOnlyList<PlannedFile> VideoGroup(Video video)
    {
        var primary = PrimaryOf(video);
        var versions = new List<Video> { primary };
        versions.AddRange(_libraryManager.GetLocalAlternateVersionIds(primary).Select(id => _libraryManager.GetItemById(id)).OfType<Video>());
        versions.AddRange(_libraryManager.GetLinkedAlternateVersions(primary));
        var files = new List<PlannedFile>();
        foreach (var v in versions.DistinctBy(v => v.Id))
        {
            if (FileOf(v) is { } f)
            {
                files.Add(f with { GroupId = primary.Id });
            }
        }

        return files;
    }

    /// <summary>Gets the primary version of a video: the owner of a local alternate version, or the primary of a linked one.</summary>
    /// <param name="video">Any version.</param>
    /// <returns>The primary version (the video itself when it is one).</returns>
    public Video PrimaryOf(Video video)
    {
        if (video.OwnerId != Guid.Empty && _libraryManager.GetItemById(video.OwnerId) is Video owner)
        {
            return owner;
        }

        return video.PrimaryVersionId is { } primaryId && _libraryManager.GetItemById(primaryId) is Video p ? p : video;
    }

    private string? LibraryRootOf(BaseItem item)
    {
        try
        {
            var path = item.Path;
            return _libraryManager.GetCollectionFolders(item)
                .SelectMany(f => f.PhysicalLocations)
                .Where(l => path.StartsWith(l.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .OrderByDescending(l => l.Length)
                .FirstOrDefault();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "No library root for {Item}", item.Path);
            return null;
        }
    }
}
