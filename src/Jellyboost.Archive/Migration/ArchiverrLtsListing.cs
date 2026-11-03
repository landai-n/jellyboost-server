using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive.Migration;

/// <summary>A file found on LTS.</summary>
/// <param name="Path">The absolute path.</param>
/// <param name="Rel">The path relative to the title directory, with <c>/</c> separators.</param>
/// <param name="Bytes">The size from stat.</param>
public sealed record LtsFile(string Path, string Rel, long Bytes);

internal sealed record LtsEntry(string Dir, string Name, bool IsDir, long Length);

/// <summary>What the pass found for one title.</summary>
public sealed class LtsTitleListing
{
    /// <summary>Gets or sets the directory that holds the title (legacy nesting undone); null for a loose file.</summary>
    public string? Dir { get; set; }

    /// <summary>Gets or sets a value indicating whether the nesting of the title directory was undone.</summary>
    public bool Nested { get; set; }

    /// <summary>Gets or sets why nothing was found (the directory or file is missing).</summary>
    public string? Missing { get; set; }

    /// <summary>Gets the files of the title: all of a directory, or the loose video with its sidecars.</summary>
    public List<LtsFile> Files { get; } = [];

    /// <summary>Gets the subdirectories of the title directory, relative, <c>/</c>-separated (also the empty ones).</summary>
    public List<string> Directories { get; } = [];
}

/// <summary>
/// The one pass over the archive disk. It reads the category directories and the directory of each title that still has to be
/// migrated (names, sizes from stat), never a file's content, and logs what it reads. Only real runs use it.
/// </summary>
public sealed class ArchiverrLtsLister
{
    private readonly string _root;
    private readonly ArchiverrData _data;
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="ArchiverrLtsLister"/> class.</summary>
    /// <param name="root">The LTS root.</param>
    /// <param name="data">What Archiverr says.</param>
    /// <param name="logger">The logger.</param>
    public ArchiverrLtsLister(string root, ArchiverrData data, ILogger logger)
    {
        _root = root;
        _data = data;
        _logger = logger;
    }

    /// <summary>Lists the titles. Several keys of the same series (season rows) share one listing.</summary>
    /// <param name="titles">The (category, name) pairs to list.</param>
    /// <param name="result">Counters, filled in.</param>
    /// <returns>The listing by <c>category/name</c>.</returns>
    public Dictionary<string, LtsTitleListing> List(IEnumerable<(string Category, string Name)> titles, LtsListingResult result)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var wanted = titles.Distinct().ToList();
        var listing = new Dictionary<string, LtsTitleListing>(StringComparer.Ordinal);
        _logger.LogInformation("Archiverr migration: reading the archive disk once under {Root} for {Count} title(s)", _root, wanted.Count);
        foreach (var group in wanted.GroupBy(t => t.Category, StringComparer.Ordinal))
        {
            var catDir = Path.Combine(_root, group.Key);
            if (!Directory.Exists(catDir))
            {
                foreach (var t in group)
                {
                    listing[t.Category + "/" + t.Name] = new LtsTitleListing { Missing = "the category directory " + catDir + " does not exist" };
                }

                continue;
            }

            var entries = Entries(catDir, result);
            if (ArchiverrNaming.IsLegacyNested(entries.Select(e => (e.Name, e.IsDir)).ToList(), group.Key))
            {
                _logger.LogInformation("Archiverr migration: category {Category} is legacy nested ({Dir}/{Category})", group.Key, catDir, group.Key);
                catDir = Path.Combine(catDir, group.Key);
                entries = Entries(catDir, result);
            }

            var byName = entries.ToDictionary(e => e.Name, StringComparer.Ordinal);
            var loose = entries.Where(e => !e.IsDir).ToList();
            foreach (var (category, name) in group)
            {
                var key = category + "/" + name;
                var l = new LtsTitleListing();
                listing[key] = l;
                if (!byName.TryGetValue(name, out var entry))
                {
                    l.Missing = "not found in " + catDir;
                    continue;
                }

                if (!entry.IsDir)
                {
                    AddLoose(l, loose, entry, result);
                    continue;
                }

                var dir = Path.Combine(catDir, name);
                if (!_data.ArchivedItems.Contains(key))
                {
                    var inner = Entries(dir, result);
                    if (ArchiverrNaming.IsLegacyNested(inner.Select(e => (e.Name, e.IsDir)).ToList(), name))
                    {
                        dir = Path.Combine(dir, name);
                        l.Nested = true;
                    }
                }

                l.Dir = dir;
                Walk(dir, dir, l, result);
            }
        }

        result.Performed = true;
        result.Seconds = started.Elapsed.TotalSeconds;
        _logger.LogInformation(
            "Archiverr migration: archive disk read: {Dirs} director(ies), {Files} file(s), {Bytes} bytes in {Seconds:F1}s",
            result.Directories,
            result.Files,
            result.Bytes,
            result.Seconds);
        return listing;
    }

    private static bool Visible(string name) => !name.StartsWith('.') && !ArchiverrNaming.IsInternalName(name);

    private static List<LtsEntry> Entries(string dir, LtsListingResult result)
    {
        result.Directories++;
        return new DirectoryInfo(dir).EnumerateFileSystemInfos()
            .Where(e => Visible(e.Name) || ArchiverrNaming.IsInternalName(e.Name))
            .Select(e => new LtsEntry(dir, e.Name, e is DirectoryInfo, e is FileInfo f ? f.Length : 0L))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static void AddLoose(LtsTitleListing l, List<LtsEntry> loose, LtsEntry video, LtsListingResult result)
    {
        var stem = Path.GetFileNameWithoutExtension(video.Name);
        var longerStems = loose.Where(e => ArchiverrNaming.IsVideoFile(e.Name)).Select(e => Path.GetFileNameWithoutExtension(e.Name)).Where(s => s.Length > stem.Length && s.StartsWith(stem, StringComparison.Ordinal)).ToList();
        l.Files.Add(new LtsFile(Path.Combine(video.Dir, video.Name), video.Name, video.Length));
        foreach (var e in loose)
        {
            if (!ArchiverrNaming.IsVideoFile(e.Name) && Visible(e.Name) && (e.Name.StartsWith(stem + ".", StringComparison.Ordinal) || e.Name.StartsWith(stem + "-", StringComparison.Ordinal))
                && !longerStems.Any(s => e.Name.StartsWith(s + ".", StringComparison.Ordinal) || e.Name.StartsWith(s + "-", StringComparison.Ordinal)))
            {
                l.Files.Add(new LtsFile(Path.Combine(e.Dir, e.Name), e.Name, e.Length));
            }
        }

        result.Files += l.Files.Count;
        result.Bytes += l.Files.Sum(f => f.Bytes);
    }

    private static void Walk(string root, string dir, LtsTitleListing l, LtsListingResult result)
    {
        result.Directories++;
        foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            if (!Visible(e.Name))
            {
                continue;
            }

            if (e is DirectoryInfo)
            {
                l.Directories.Add(Path.GetRelativePath(root, e.FullName).Replace('\\', '/'));
                Walk(root, e.FullName, l, result);
            }
            else if (e is FileInfo f)
            {
                l.Files.Add(new LtsFile(f.FullName, Path.GetRelativePath(root, f.FullName).Replace('\\', '/'), f.Length));
                result.Files++;
                result.Bytes += f.Length;
            }
        }
    }
}
