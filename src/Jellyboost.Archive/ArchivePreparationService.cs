using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>What <see cref="ArchivePreparationService.PrepareAsync"/> did for one item.</summary>
/// <param name="ItemId">The item.</param>
/// <param name="ImagesCopied">Images that were next to the media and now live in the internal metadata path.</param>
/// <param name="NfoCopied">Whether an NFO next to the media was copied as a backup into the internal metadata path.</param>
public sealed record ArchivePreparationResult(Guid ItemId, int ImagesCopied, bool NfoCopied);

/// <summary>
/// Everything that must be true before a media file leaves STS, so the item renders, details and all, without the disk:
/// images and the NFO saved next to the media are copied into the internal metadata path on STS and the item's
/// <c>ImageInfos</c> point at the copies (so image validation does not drop them when the originals move).
/// Season and series artwork is never touched: it stays on STS. External subtitle paths are rewritten after the move by
/// <see cref="RewriteExternalSubtitlePaths"/>, once the target paths are known.
/// </summary>
/// <remarks>
/// <b>Explicit full refresh of an archived item</b> (decided behaviour): it runs the remote metadata and image providers
/// only. Local image providers, local metadata (NFO) readers, ffprobe and all metadata savers are filtered out for an item whose
/// path is on LTS (hooks in <c>ProviderManager</c> and <c>MetadataService</c>), so such a refresh never touches LTS and writes
/// nothing next to the media. Automatic refreshes (library scan, "default" refresh mode) skip the item entirely.
/// </remarks>
public sealed class ArchivePreparationService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaStreamRepository _mediaStreams;
    private readonly ILogger<ArchivePreparationService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchivePreparationService"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="mediaStreams">The media stream repository.</param>
    /// <param name="logger">The logger.</param>
    public ArchivePreparationService(ILibraryManager libraryManager, IMediaStreamRepository mediaStreams, ILogger<ArchivePreparationService> logger)
    {
        _libraryManager = libraryManager;
        _mediaStreams = mediaStreams;
        _logger = logger;
    }

    /// <summary>Copies the images and NFO saved next to the media of an item into the internal metadata path.</summary>
    /// <param name="itemId">The (episode, movie or alternate version) item whose file is about to move.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What was done.</returns>
    public async Task<ArchivePreparationResult> PrepareAsync(Guid itemId, CancellationToken cancellationToken)
    {
        var item = _libraryManager.GetItemById(itemId) ?? throw new InvalidOperationException("Unknown item " + itemId);
        var mediaDir = Path.GetDirectoryName(item.Path);
        var internalDir = item.GetInternalMetadataPath();
        var copied = 0;
        var nfo = false;

        if (!string.IsNullOrEmpty(mediaDir) && item.IsFileProtocol)
        {
            var infos = item.ImageInfos.ToList();
            foreach (var image in infos.Where(i => i.IsLocalFile).ToList())
            {
                var dir = Path.GetDirectoryName(image.Path);
                if (!string.Equals(dir, mediaDir, StringComparison.Ordinal))
                {
                    continue; // already in the internal metadata path (or season/series artwork living elsewhere)
                }

                Directory.CreateDirectory(internalDir);
                var target = Path.Combine(internalDir, "jb-" + Path.GetFileName(image.Path));
                File.Copy(image.Path, target, true);
                image.Path = target;
                image.DateModified = File.GetLastWriteTimeUtc(target);
                copied++;
            }

            if (copied > 0)
            {
                item.ImageInfos = infos.ToArray();
                await item.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, cancellationToken).ConfigureAwait(false);
            }

            var nfoPath = Path.ChangeExtension(item.Path, ".nfo");
            if (File.Exists(nfoPath))
            {
                Directory.CreateDirectory(internalDir);
                File.Copy(nfoPath, Path.Combine(internalDir, Path.GetFileName(nfoPath)), true);
                nfo = true;
            }
        }

        _logger.LogInformation("Prepared {Item} for archiving: {Images} image(s) copied, nfo backup {Nfo}", item.Path, copied, nfo);
        return new ArchivePreparationResult(itemId, copied, nfo);
    }

    /// <summary>
    /// Rewrites the paths of the external subtitle streams of an item after their files moved (or moved back).
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="map">Old path to new path, for each moved sidecar.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of streams rewritten.</returns>
    public int RewriteExternalSubtitlePaths(Guid itemId, IReadOnlyDictionary<string, string> map, CancellationToken cancellationToken)
    {
        var streams = _mediaStreams.GetMediaStreams(new MediaStreamQuery { ItemId = itemId }).ToList();
        var changed = 0;
        foreach (var s in streams)
        {
            if (s.IsExternal && s.Path is { } p && map.TryGetValue(p, out var target))
            {
                s.Path = target;
                changed++;
            }
        }

        if (changed > 0)
        {
            _mediaStreams.SaveMediaStreams(itemId, streams, cancellationToken);
        }

        return changed;
    }
}
