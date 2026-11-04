using System;

namespace Jellyboost.Abstractions;

/// <summary>
/// Static entry point used by the Jellyboost hooks in upstream code. Upstream entities (<c>Folder</c>, <c>BaseItem</c>) have
/// no dependency injection, so the hooks read <see cref="Current"/>; the Jellyboost archive sets it at startup from the
/// registered <see cref="IArchiveInventory"/>. Until then (and whenever the archive is not configured) nothing is archived.
/// </summary>
public static class ArchiveGate
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, IDisposable> Owned = new();
    private static readonly System.Threading.AsyncLocal<string?> LtsAllowance = new();

    /// <summary>
    /// Allows <see cref="ThrowIfArchived"/> to pass for the current async flow only (an <c>AsyncLocal</c>, so no other request or
    /// background task gets the exemption), for a deliberate one-off read of LTS such as a one-off probe.
    /// </summary>
    /// <param name="reason">Who asks and why (kept for diagnostics).</param>
    /// <returns>A scope; dispose to close the allowance.</returns>
    public static IDisposable AllowLtsAccess(string reason)
    {
        var previous = LtsAllowance.Value;
        LtsAllowance.Value = reason;
        return new AllowanceScope(previous);
    }

    /// <summary>Gets the reason of the allowance open in the current async flow, if any.</summary>
    public static string? CurrentAllowance => LtsAllowance.Value;

    /// <summary>Gets or sets the inventory answering the hooks. Never null.</summary>
    public static IArchiveInventory Current { get; set; } = NullArchiveInventory.Instance;

    /// <summary>Gets or sets the registry of readers. Never null.</summary>
    public static IFileReaderRegistry Readers { get; set; } = NullFileReaderRegistry.Instance;

    /// <summary>Gets or sets the activity listener (prewarm). Null while the archive is off.</summary>
    public static IArchiveActivity? Activity { get; set; }

    /// <summary>Gets or sets the pre-roll listener (warm-up of the item behind an intro). Independent of the archive: it also works without an LTS root.</summary>
    public static IPrerollActivity? Preroll { get; set; }

    /// <summary>Tells Jellyboost that intros were served for an item (warm-up). Never throws and never blocks.</summary>
    /// <param name="itemId">The item that plays after the intros.</param>
    /// <param name="userId">The user.</param>
    /// <param name="introIds">The intro item ids.</param>
    public static void NotifyIntrosServed(Guid itemId, Guid userId, System.Collections.Generic.IReadOnlyList<Guid> introIds)
    {
        try
        {
            Preroll?.OnIntrosServed(itemId, userId, introIds);
        }
        catch (Exception)
        {
            // warm-up is best effort and must never fail an intros request
        }
    }

    /// <summary>
    /// Makes a file result count as a reader of <paramref name="path"/> for the time the response is written. A no-op while
    /// archiving is off.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="path">The file it serves.</param>
    /// <param name="kind">The kind of reader.</param>
    /// <returns>The result to return from the action.</returns>
    public static Microsoft.AspNetCore.Mvc.ActionResult TrackReader(Microsoft.AspNetCore.Mvc.ActionResult result, string path, ArchiveReaderKind kind = ArchiveReaderKind.Stream)
        => Current.IsEnabled && !string.IsNullOrEmpty(path) ? new ArchiveReaderResult(result, path, kind) : result;

    /// <summary>Registers a long-lived reader (a transcode job) owned by <paramref name="owner"/>, until <see cref="ReleaseOwner"/>.</summary>
    /// <param name="owner">The object whose life the reader follows.</param>
    /// <param name="path">The file read.</param>
    /// <param name="kind">The kind of reader.</param>
    public static void TrackOwner(object owner, string? path, ArchiveReaderKind kind = ArchiveReaderKind.Transcode)
    {
        if (!Current.IsEnabled || string.IsNullOrEmpty(path))
        {
            return;
        }

        var scope = Readers.Acquire(path, kind);
        lock (Owned)
        {
            if (Owned.TryGetValue(owner, out var previous))
            {
                previous.Dispose();
                Owned.Remove(owner);
            }

            Owned.Add(owner, scope);
        }
    }

    /// <summary>Ends the reader registered for <paramref name="owner"/>; safe to call twice.</summary>
    /// <param name="owner">The owner.</param>
    public static void ReleaseOwner(object owner)
    {
        IDisposable? scope;
        lock (Owned)
        {
            if (!Owned.TryGetValue(owner, out scope))
            {
                return;
            }

            Owned.Remove(owner);
        }

        scope.Dispose();
    }

    /// <summary>Tells the archive an item's details were requested (prewarm). Never throws.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="userId">The user.</param>
    public static void NotifyItemDetails(Guid itemId, Guid userId)
    {
        try
        {
            if (Current.IsEnabled)
            {
                Activity?.OnItemDetails(itemId, userId);
            }
        }
        catch (Exception)
        {
            // prewarm is best effort and must never fail a details request
        }
    }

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
        if (IsArchivedPath(path) && LtsAllowance.Value is null)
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

    private sealed class AllowanceScope : IDisposable
    {
        private readonly string? _previous;

        public AllowanceScope(string? previous) => _previous = previous;

        public void Dispose() => LtsAllowance.Value = _previous;
    }
}
