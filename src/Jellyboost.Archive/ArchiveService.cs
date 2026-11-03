using System.Text.Json;
using Jellyboost.Data.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>
/// Moves a media file (and its sidecars) between STS and LTS and keeps the library items pointing at it. The spike version
/// moves with <see cref="File.Move(string, string)"/>; the real mover copies, verifies and swaps in a single transaction.
/// </summary>
public sealed class ArchiveService
{
    /// <summary>Name of the file left in an emptied season (or series) folder so tools do not remove the folder.</summary>
    public const string MarkerFileName = ".jellyboost";

    private readonly ArchiveInventory _inventory;
    private readonly ArchivePreparationService _preparation;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<ArchiveService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveService"/> class.
    /// </summary>
    /// <param name="inventory">The inventory.</param>
    /// <param name="preparation">The pre-archive preparation.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="logger">The logger.</param>
    public ArchiveService(ArchiveInventory inventory, ArchivePreparationService preparation, ILibraryManager libraryManager, ILogger<ArchiveService> logger)
    {
        _inventory = inventory;
        _preparation = preparation;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>Moves a file to LTS, writes its inventory row and points its items at the LTS path.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The inventory row.</returns>
    public async Task<StorageTier> ArchiveFileAsync(ArchiveFileRequest request, CancellationToken cancellationToken)
    {
        foreach (var itemId in request.ItemIds)
        {
            await _preparation.PrepareAsync(itemId, cancellationToken).ConfigureAwait(false);
        }

        var relative = Path.GetRelativePath(request.LibraryRoot, request.StsPath);
        var ltsPath = Path.Combine(_inventory.LtsPrefix, relative);
        var ltsDir = Path.GetDirectoryName(ltsPath)!;
        var stsDir = Path.GetDirectoryName(request.StsPath)!;
        Directory.CreateDirectory(ltsDir);

        var baseName = Path.GetFileNameWithoutExtension(request.StsPath);
        var sidecars = new List<ArchiveInventory.SidecarPair>();
        foreach (var file in Directory.EnumerateFiles(stsDir, baseName + "*").Where(f => f != request.StsPath && Path.GetFileName(f).Length > baseName.Length && Path.GetFileName(f)[baseName.Length] is '.' or '-'))
        {
            var target = Path.Combine(ltsDir, Path.GetFileName(file));
            File.Move(file, target);
            sidecars.Add(new ArchiveInventory.SidecarPair(file, target));
        }

        var bytes = new FileInfo(request.StsPath).Length;
        File.Move(request.StsPath, ltsPath);

        // the folder stays on STS, with a marker, so Sonarr/the scanner never see an empty season as gone
        await File.WriteAllTextAsync(Path.Combine(stsDir, MarkerFileName), string.Empty, cancellationToken).ConfigureAwait(false);

        var row = new StorageTier
        {
            FileId = Guid.NewGuid(),
            ItemIds = JsonSerializer.Serialize(request.ItemIds),
            SeriesId = request.SeriesId,
            SeasonId = request.SeasonId,
            Tier = StorageTier.Lts,
            StsPath = request.StsPath,
            LtsPath = ltsPath,
            Sidecars = JsonSerializer.Serialize(sidecars),
            Bytes = bytes,
            MovedAt = DateTime.UtcNow,
        };

        // inventory first (serving path flips here), then the items; both are answered from memory by the hooks
        await _inventory.UpsertAsync(row, cancellationToken).ConfigureAwait(false);
        foreach (var itemId in request.ItemIds)
        {
            var item = _libraryManager.GetItemById(itemId) ?? throw new InvalidOperationException("Unknown item " + itemId);
            item.Path = ltsPath;
            _preparation.RewriteExternalSubtitlePaths(itemId, sidecars.ToDictionary(c => c.Sts, c => c.Lts), cancellationToken);

            // through the library manager, not raw SQL: LibraryManager caches Video instances, so a raw DB write would leave
            // a stale Path in memory. ItemUpdateType.None keeps the refresh pipeline out of it.
            await _libraryManager.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.None, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Archived {Sts} to {Lts}", request.StsPath, ltsPath);
        return row;
    }
}
