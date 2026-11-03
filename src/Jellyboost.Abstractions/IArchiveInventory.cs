using System;

namespace Jellyboost.Abstractions;

/// <summary>
/// What upstream code may ask about archived (long term storage, LTS) media files. Answers must come from memory or from
/// <c>jellyboost.db</c>, never from the disk: asking must never wake the archive disk.
/// </summary>
public interface IArchiveInventory
{
    /// <summary>
    /// Gets a value indicating whether the archive is configured. When false every question is answered "no".
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>Gets a value indicating whether a path is on LTS (a media file or a sidecar that has been archived).</summary>
    /// <param name="path">A file or directory path; null and empty are never archived.</param>
    /// <returns>True when the path is inside the archive.</returns>
    bool IsArchivedPath(string? path);

    /// <summary>Gets a value indicating whether the media file of an item is on LTS (the inventory tier is LTS).</summary>
    /// <param name="itemId">The library item id.</param>
    /// <returns>True when the item's file is archived.</returns>
    bool IsArchivedItem(Guid itemId);

    /// <summary>Gets a value indicating whether a folder item (season, series) has at least one archived file below it.</summary>
    /// <param name="folderId">The season or series item id.</param>
    /// <returns>True when something below it is on LTS, so the folder must not be removed because its STS directory is empty or gone.</returns>
    bool HasArchivedFiles(Guid folderId);

    /// <summary>
    /// Gets the library (STS) path of an item whose file may be archived. Keys derived from the item path (image cache tags)
    /// use it, so moving a file between tiers does not invalidate the clients' cached images.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="path">The item's current path.</param>
    /// <returns>The STS path when the item is archived, otherwise <paramref name="path"/>.</returns>
    string GetLibraryPath(Guid itemId, string path);

    /// <summary>
    /// Resolves the path that must be read right now for a media source, from the inventory. Called on every stream
    /// request, so a cached <c>MediaSourceInfo.Path</c> never decides which disk is read.
    /// </summary>
    /// <param name="mediaSourceId">The media source id (the item id of the version).</param>
    /// <param name="path">The path the caller has (possibly stale).</param>
    /// <returns>The path to read: the current serving path of the file, or <paramref name="path"/> when unknown.</returns>
    string ResolveServingPath(Guid mediaSourceId, string path);

    /// <summary>
    /// Maps a media file or sidecar path (library or archive side, as stored in the DB) to the one that is served right now.
    /// For subtitles, attachments and anything else read by path rather than by media source id.
    /// </summary>
    /// <param name="path">A path, possibly stale.</param>
    /// <returns>The path to read, or <paramref name="path"/> when the inventory does not know it.</returns>
    string ResolveFilePath(string path);

    /// <summary>
    /// Called by the library scan when a file shows up at the STS path of an item whose file is archived (a downloader
    /// replaced it, for instance an upgrade). The new STS file becomes the STS copy and the old LTS copy is queued for
    /// deferred deletion. Must be quick and must not touch the archive disk.
    /// </summary>
    /// <param name="itemId">The library item id.</param>
    /// <param name="stsPath">The path of the file that appeared.</param>
    /// <returns>True when the file was accepted as the new STS copy and the caller must point the item at it; false when it
    /// was ignored (not archived, or the mover is working on the file).</returns>
    bool NotifyStsFileAppeared(Guid itemId, string stsPath);
}
