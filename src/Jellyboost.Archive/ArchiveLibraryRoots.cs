using MediaBrowser.Controller.Library;

namespace Jellyboost.Archive;

/// <summary>
/// Tells whether a library root looks mounted. An unmounted disk usually leaves an empty mount point behind, so an empty or
/// missing root is not evidence of anything: nothing may be removed or deleted because of what is (not) found there.
/// Looks at STS only; never touches the archive disk.
/// </summary>
public static class ArchiveLibraryRoots
{
    /// <summary>Gets a value indicating whether the library root that holds a path exists and is not empty.</summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="path">A path under a library root.</param>
    /// <param name="cache">Answers already found, by root (one directory listing per root per pass).</param>
    /// <returns>False when the root is missing or empty, or when the path is under no library root.</returns>
    public static bool IsAvailable(ILibraryManager libraryManager, string path, Dictionary<string, bool> cache)
    {
        var root = RootOf(libraryManager, path);
        if (root is null)
        {
            return false; // not (or no longer) in any library: it cannot be judged
        }

        return IsRootAvailable(root, cache);
    }

    /// <summary>Gets a value indicating whether every library root looks mounted.</summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <returns>True when all roots exist and are not empty (also when there are none).</returns>
    public static bool AllAvailable(ILibraryManager libraryManager)
    {
        var cache = new Dictionary<string, bool>(StringComparer.Ordinal);
        return libraryManager.GetVirtualFolders()
            .SelectMany(f => f.Locations ?? [])
            .Select(l => Path.TrimEndingDirectorySeparator(l) + Path.DirectorySeparatorChar)
            .Distinct(StringComparer.Ordinal)
            .All(root => IsRootAvailable(root, cache));
    }

    private static string? RootOf(ILibraryManager libraryManager, string path)
        => libraryManager.GetVirtualFolders()
            .SelectMany(f => f.Locations ?? [])
            .Select(l => Path.TrimEndingDirectorySeparator(l) + Path.DirectorySeparatorChar)
            .Where(l => path.StartsWith(l, StringComparison.Ordinal))
            .OrderByDescending(l => l.Length)
            .FirstOrDefault();

    private static bool IsRootAvailable(string root, Dictionary<string, bool> cache)
    {
        if (!cache.TryGetValue(root, out var available))
        {
            try
            {
                available = Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                available = false;
            }

            cache[root] = available;
        }

        return available;
    }
}
