using System;

namespace Jellyboost.Abstractions;

/// <summary>
/// Static entry point used by the Jellyboost hooks in upstream code. Upstream entities (<c>Folder</c>, <c>BaseItem</c>) have
/// no dependency injection, so the hooks read <see cref="Current"/>; the Jellyboost archive sets it at startup from the
/// registered <see cref="IArchiveInventory"/>. Until then (and whenever the archive is not configured) nothing is archived.
/// </summary>
public static class ArchiveGate
{
    /// <summary>Gets or sets the inventory answering the hooks. Never null.</summary>
    public static IArchiveInventory Current { get; set; } = NullArchiveInventory.Instance;

    /// <summary>Gets a value indicating whether the path is on LTS.</summary>
    /// <param name="path">The path.</param>
    /// <returns>True when archived.</returns>
    public static bool IsArchivedPath(string? path) => Current.IsEnabled && Current.IsArchivedPath(path);

    /// <summary>Gets a value indicating whether the item's media file is on LTS.</summary>
    /// <param name="itemId">The item id.</param>
    /// <returns>True when archived.</returns>
    public static bool IsArchivedItem(Guid itemId) => Current.IsEnabled && Current.IsArchivedItem(itemId);

    /// <summary>Gets a value indicating whether a folder item has archived files below it.</summary>
    /// <param name="folderId">The folder item id.</param>
    /// <returns>True when so.</returns>
    public static bool HasArchivedFiles(Guid folderId) => Current.IsEnabled && Current.HasArchivedFiles(folderId);

    /// <summary>Gets the library path of an item (the STS path while archived).</summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="path">The item's current path.</param>
    /// <returns>The stable path.</returns>
    public static string GetLibraryPath(Guid itemId, string path) => Current.IsEnabled ? Current.GetLibraryPath(itemId, path) : path;

    /// <summary>Resolves the current serving path of a media source.</summary>
    /// <param name="mediaSourceId">The media source id.</param>
    /// <param name="path">The caller's path.</param>
    /// <returns>The path to read.</returns>
    public static string ResolveServingPath(Guid mediaSourceId, string path)
        => Current.IsEnabled ? Current.ResolveServingPath(mediaSourceId, path) : path;

    /// <summary>
    /// Defence in depth for code that spawns work on a file by path (ffprobe, image extraction): refuses an archived path, so
    /// a missed gate can never wake the archive disk.
    /// </summary>
    /// <param name="path">The path about to be read.</param>
    /// <exception cref="InvalidOperationException">The path is on LTS.</exception>
    public static void ThrowIfArchived(string? path)
    {
        if (IsArchivedPath(path))
        {
            throw new InvalidOperationException("Refusing to read an archived file in the background: " + path);
        }
    }

    /// <summary>Resolves a file or sidecar path to the one served right now.</summary>
    /// <param name="path">The path, possibly stale.</param>
    /// <returns>The path to read.</returns>
    public static string ResolveFilePath(string path) => Current.IsEnabled && !string.IsNullOrEmpty(path) ? Current.ResolveFilePath(path) : path;

    /// <summary>Tells the inventory a file appeared at the STS path of an archived item.</summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="stsPath">The path of the new file.</param>
    /// <returns>True when the item must now point at <paramref name="stsPath"/>.</returns>
    public static bool NotifyStsFileAppeared(Guid itemId, string stsPath)
        => Current.IsEnabled && Current.NotifyStsFileAppeared(itemId, stsPath);

    /// <summary>
    /// Keeps the archived local alternate versions of a video when a scan finds a shorter list (their files are not on STS).
    /// </summary>
    /// <param name="current">The alternate version paths the item has (library paths).</param>
    /// <param name="scanned">The ones the scan found.</param>
    /// <param name="idOf">Computes the item id of an alternate version from its library path.</param>
    /// <returns>The scanned list plus the archived ones that were missing, or <paramref name="scanned"/> itself when nothing is archived.</returns>
    public static string[] KeepArchivedAlternates(string[] current, string[] scanned, Func<string, Guid> idOf)
    {
        if (!Current.IsEnabled)
        {
            return scanned;
        }

        var kept = new System.Collections.Generic.List<string>(scanned);
        foreach (var path in current)
        {
            if (Array.IndexOf(scanned, path) < 0 && Current.IsArchivedItem(idOf(path)))
            {
                kept.Add(path);
            }
        }

        return kept.Count == scanned.Length ? scanned : kept.ToArray();
    }
}
