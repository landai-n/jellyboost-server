using System.Text.RegularExpressions;

namespace Jellyboost.Archive.Migration;

/// <summary>What kind of title a category of the Archiverr archive holds.</summary>
public enum ArchiverrKind
{
    /// <summary>A movie (a folder or a loose file).</summary>
    Movie,

    /// <summary>A series, whole or by season.</summary>
    Series,

    /// <summary>An artist or album category: not migrated.</summary>
    Music,
}

/// <summary>An episode number found in a file name.</summary>
/// <param name="Season">The season, when the name carries it.</param>
/// <param name="Episode">The first episode.</param>
/// <param name="EpisodeEnd">The last episode of a multi-episode file, if any.</param>
public readonly record struct ParsedEpisode(int? Season, int Episode, int? EpisodeEnd);

/// <summary>
/// Pure helpers that mirror the naming rules of Archiverr (<c>fs.ts</c>, <c>placeholders.ts</c>, <c>seasons.ts</c>), so the
/// migration reads the archive disk the way Archiverr wrote it.
/// </summary>
public static partial class ArchiverrNaming
{
    /// <summary>Name of the marker file in the stub folders of Archiverr.</summary>
    public const string StubMarkerFile = ".archiverr.json";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".webm", ".mpg", ".mpeg", ".flv", ".iso", ".vob", ".divx",
    };

    /// <summary>Categories that hold series (the defaults of <c>SEASON_CATEGORIES</c>).</summary>
    public static readonly string[] SeasonCategories = ["series", "tv"];

    /// <summary>Categories that hold albums (the default of <c>ALBUM_CATEGORIES</c>).</summary>
    public static readonly string[] AlbumCategories = ["music"];

    /// <summary>Gets the kind of a category, as Archiverr decides it.</summary>
    /// <param name="category">The category (first segment of an item key).</param>
    /// <returns>The kind.</returns>
    public static ArchiverrKind KindOf(string category)
    {
        var c = category.ToLowerInvariant();
        if (AlbumCategories.Contains(c))
        {
            return ArchiverrKind.Music;
        }

        return SeasonCategories.Contains(c) ? ArchiverrKind.Series : ArchiverrKind.Movie;
    }

    /// <summary>Gets a value indicating whether a file name is a video file.</summary>
    /// <param name="name">The file name.</param>
    /// <returns>True for a video extension.</returns>
    public static bool IsVideoFile(string name) => VideoExtensions.Contains(Path.GetExtension(name));

    /// <summary>Gets the folder name of the stub of an item: the name without its video extension (<c>stubName</c>).</summary>
    /// <param name="itemName">The second segment of the item key.</param>
    /// <returns>The stub folder name.</returns>
    public static string StubName(string itemName)
        => IsVideoFile(itemName) ? itemName[..^Path.GetExtension(itemName).Length] : itemName;

    /// <summary>Gets the season number of a season folder name (<c>parseSeasonIndex</c>).</summary>
    /// <param name="name">The folder name.</param>
    /// <returns>The season number (0 for specials), or null.</returns>
    public static int? ParseSeasonIndex(string name)
    {
        var n = name.Trim();
        if (SpecialsRegex().IsMatch(n))
        {
            return 0;
        }

        var m = SeasonFolderRegex().Match(n);
        return m.Success ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// Archiverr's <c>isLegacyNested</c>: a directory whose only entry (internal names aside) is a directory with the same name,
    /// the artifact of the old <c>rsync -a src dst</c> without slashes.
    /// </summary>
    /// <param name="entries">The entry names of the directory, with a flag telling if each is a directory.</param>
    /// <param name="dirName">The name of the directory itself.</param>
    /// <returns>True when nested.</returns>
    public static bool IsLegacyNested(IReadOnlyCollection<(string Name, bool IsDirectory)> entries, string dirName)
    {
        var visible = entries.Where(e => !IsInternalName(e.Name)).ToList();
        return visible.Count == 1 && visible[0].Name == dirName && visible[0].IsDirectory;
    }

    /// <summary>Gets a value indicating whether a name is one of Archiverr's own working names.</summary>
    /// <param name="name">The name.</param>
    /// <returns>True for trash and incoming folders.</returns>
    public static bool IsInternalName(string name) => name.StartsWith(".archiverr-trash-", StringComparison.Ordinal) || name.StartsWith(".archiverr-incoming-", StringComparison.Ordinal);

    /// <summary>Finds the season and episode numbers in a file name (<c>S01E02</c>, <c>S01E02-E03</c>, <c>S01E02E03</c>, <c>1x02</c>).</summary>
    /// <param name="fileName">The file name.</param>
    /// <returns>The numbers, or null when the name carries none.</returns>
    public static ParsedEpisode? ParseEpisode(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        var m = SxxEyyRegex().Match(name);
        if (m.Success)
        {
            var season = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            var first = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            int? end = null;
            foreach (Match n in NumberRegex().Matches(m.Groups[3].Value))
            {
                end = int.Parse(n.Value, System.Globalization.CultureInfo.InvariantCulture);
            }

            return new ParsedEpisode(season, first, end > first ? end : null);
        }

        m = NxNNRegex().Match(name);
        if (m.Success)
        {
            var first = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            int? end = m.Groups[3].Success ? int.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
            return new ParsedEpisode(int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), first, end > first ? end : null);
        }

        m = EpisodeOnlyRegex().Match(name);
        return m.Success ? new ParsedEpisode(null, int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), null) : null;
    }

    /// <summary>Gets a readable episode title from a file name: what follows the episode marker, if anything.</summary>
    /// <param name="fileName">The file name.</param>
    /// <param name="episode">The episode number used as the fallback ("Episode 3").</param>
    /// <returns>The title.</returns>
    public static string EpisodeTitle(string fileName, int episode)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        var m = SxxEyyRegex().Match(name);
        if (m.Success)
        {
            var rest = name[(m.Index + m.Length)..].Trim(' ', '.', '_', '-');
            rest = rest.Replace('.', ' ').Replace('_', ' ').Trim();
            if (rest.Length > 0 && !QualityTagRegex().IsMatch(rest))
            {
                return rest;
            }
        }

        return "Episode " + episode.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"^specials?$", RegexOptions.IgnoreCase)]
    private static partial Regex SpecialsRegex();

    [GeneratedRegex(@"^(?:season|saison|s)[\s._-]*(\d{1,3})(?![0-9a-z])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonFolderRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[Ss](\d{1,3})[ ._-]?[Ee](\d{1,4})((?:[-_.]?[Ee]\d{1,4}|-\d{1,4}(?![\dA-Za-z]))*)")]
    private static partial Regex SxxEyyRegex();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})x(\d{2,3})(?:-(\d{2,3}))?(?![\dA-Za-z])")]
    private static partial Regex NxNNRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[Ee](?:p(?:isode)?)?[ ._-]?(\d{1,4})(?![\dA-Za-z])")]
    private static partial Regex EpisodeOnlyRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"^(?:\d{3,4}p|x26[45]|h\.?26[45]|web|bluray|hdtv)", RegexOptions.IgnoreCase)]
    private static partial Regex QualityTagRegex();
}
