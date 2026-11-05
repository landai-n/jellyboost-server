using Jellyboost.Grab;

namespace Jellyboost.Releases;

/// <summary>Which files of an item jellyboost-grab reports an item for.</summary>
public static class ReleasesCoverage
{
    /// <summary>
    /// Matches the items of a lookup to the files that were asked for. jellyboost-grab names a file by the path Jellyfin sees, so a
    /// file is covered when an item has exactly its path (no translation, no counting).
    /// </summary>
    /// <param name="files">The files asked for.</param>
    /// <param name="live">The items jellyboost-grab returned.</param>
    /// <returns>For each file, whether an item stands for it.</returns>
    public static bool[] Covered(IReadOnlyList<ReleasesFile> files, IReadOnlyList<ReleasesItem> live)
    {
        var paths = live.Where(i => i.Path is { Length: > 0 }).Select(i => GrabLtsGuard.Normalize(i.Path!)).ToHashSet(StringComparer.Ordinal);
        return files.Select(f => paths.Contains(GrabLtsGuard.Normalize(f.StsPath))).ToArray();
    }
}
