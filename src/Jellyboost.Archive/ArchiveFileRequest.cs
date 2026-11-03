namespace Jellyboost.Archive;

/// <summary>What to archive: one media file and the library items it carries.</summary>
/// <param name="StsPath">The library path of the file.</param>
/// <param name="LibraryRoot">The library path it lives under; the LTS path is the library root's name plus the path below it (see <see cref="ArchiveLayout"/>).</param>
/// <param name="ItemIds">The items of the file (several for a multi-episode file).</param>
/// <param name="SeriesId">The series, if any.</param>
/// <param name="SeasonId">The season, if any.</param>
public sealed record ArchiveFileRequest(string StsPath, string LibraryRoot, IReadOnlyList<Guid> ItemIds, Guid? SeriesId = null, Guid? SeasonId = null);
