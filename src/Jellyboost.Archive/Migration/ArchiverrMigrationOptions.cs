namespace Jellyboost.Archive.Migration;

/// <summary>Settings of one run of the Archiverr migration.</summary>
public sealed class ArchiverrMigrationOptions
{
    /// <summary>Gets or sets the path of <c>archiverr.db</c> as this server sees it.</summary>
    public string DatabasePath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the stub roots (<c>/media/archived/movies</c>...), one per category; the last segment names the category. When
    /// empty, library paths whose parent folder is called <c>archived</c> (Archiverr's default placeholder folder) are used.
    /// </summary>
    public List<string> StubRoots { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether the new episodes, series and movies get a full metadata refresh from the remote
    /// providers (the stub's provider ids make the match exact). Remote providers only: a refresh never reads LTS.
    /// </summary>
    public bool RefreshMetadata { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether each migrated media file is probed once (streams, runtime, chapters), through
    /// Jellyfin's normal probe path, so the items are complete without a probe at playback time. Real runs only; the archive disk
    /// is awake for the migration anyway.
    /// </summary>
    public bool ProbeMedia { get; set; } = true;

    /// <summary>
    /// Gets or sets the delay before the startup step looks at the library, so it does not compete with the server starting.
    /// </summary>
    public TimeSpan StartupDelay { get; set; } = TimeSpan.FromSeconds(30);
}
