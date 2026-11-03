namespace Jellyboost.Archive;

/// <summary>
/// Where a library file lives on LTS: <c>LtsRoot + the path relative to the PARENT of the library root</c>, so
/// <c>/media/series/Show/Season 1/x.mkv</c> is <c>/archives/series/Show/Season 1/x.mkv</c> (Archiverr's layout). Shared by the mover and the
/// Archiverr migration so old and new archives are one tree.
/// </summary>
public static class ArchiveLayout
{
    /// <summary>Gets the LTS path of a library file.</summary>
    /// <param name="ltsPrefix">The LTS root.</param>
    /// <param name="libraryRoot">The library path the file lives under (for instance <c>/media/series</c>).</param>
    /// <param name="stsPath">The library path of the file.</param>
    /// <returns>The LTS path.</returns>
    public static string LtsPathFor(string ltsPrefix, string libraryRoot, string stsPath)
    {
        var root = Path.TrimEndingDirectorySeparator(libraryRoot);
        var leaf = Path.GetFileName(root);
        if (leaf.Length == 0)
        {
            throw new InvalidOperationException("A library at the root of a volume cannot be archived: " + libraryRoot);
        }

        return Path.Combine(ltsPrefix, leaf, Path.GetRelativePath(root, stsPath));
    }

    /// <summary>Refuses a library whose leaf name is shared with another library root, because both would map to the same LTS directory.</summary>
    /// <param name="libraryRoot">The library root being archived.</param>
    /// <param name="allRoots">Every library root of the server.</param>
    /// <exception cref="InvalidOperationException">Another root has the same leaf name.</exception>
    public static void EnsureUniqueLeaf(string libraryRoot, IEnumerable<string> allRoots)
    {
        var root = Path.TrimEndingDirectorySeparator(libraryRoot);
        var leaf = Path.GetFileName(root);
        var clash = allRoots.Select(Path.TrimEndingDirectorySeparator)
            .FirstOrDefault(r => !string.Equals(r, root, StringComparison.Ordinal) && string.Equals(Path.GetFileName(r), leaf, StringComparison.OrdinalIgnoreCase));
        if (clash is not null)
        {
            throw new InvalidOperationException($"Refusing to archive: the library paths {root} and {clash} are both named '{leaf}' and would share the LTS directory '{leaf}'. Rename one of them.");
        }
    }
}
