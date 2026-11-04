using Jellyboost.Archive.Arr;

namespace Jellyboost.Releases;

/// <summary>Which files of an item arr-releases reports an item for.</summary>
public static class ReleasesCoverage
{
    /// <summary>
    /// Matches the items of a lookup to the files that were asked for. An item names its file by the path the arr uses, which is
    /// compared with the STS path translated to the arr's namespace. An item that cannot be matched that way (no path, no path
    /// mapping) still stands for one file that no item matched, so a file is never counted twice.
    /// </summary>
    /// <param name="files">The files asked for.</param>
    /// <param name="live">The items arr-releases returned.</param>
    /// <param name="mapper">Jellyfin to arr path translation; null = match by count only.</param>
    /// <returns>For each file, whether an item stands for it.</returns>
    public static bool[] Covered(IReadOnlyList<ReleasesFile> files, IReadOnlyList<ReleasesItem> live, ArrPathMapper? mapper)
    {
        var covered = new bool[files.Count];
        if (live.Count == 0 || files.Count == 0)
        {
            return covered;
        }

        var matchedItems = new bool[live.Count];
        for (var f = 0; f < files.Count; f++)
        {
            for (var i = 0; i < live.Count; i++)
            {
                if (live[i].Path is not { Length: > 0 } itemPath || !Enum.TryParse<ArrServiceKind>(live[i].App, true, out var kind))
                {
                    continue;
                }

                string? expected = null;
                try
                {
                    expected = mapper?.ToArr(kind, files[f].StsPath);
                }
                catch (Exception e) when (e is ArrPathNotMappedException or ArrLtsPathException)
                {
                    // not covered by a mapping: matched by count below
                }

                if (expected is not null && string.Equals(ArrPathMapper.Normalize(itemPath), expected, StringComparison.Ordinal))
                {
                    covered[f] = true;
                    matchedItems[i] = true;
                }
            }
        }

        var spare = matchedItems.Count(m => !m);
        for (var f = 0; f < files.Count && spare > 0; f++)
        {
            if (!covered[f])
            {
                covered[f] = true;
                spare--;
            }
        }

        return covered;
    }
}
