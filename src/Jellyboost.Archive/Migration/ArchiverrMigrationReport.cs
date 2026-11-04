namespace Jellyboost.Archive.Migration;

/// <summary>What happened to one title (or one season of a series) of the Archiverr archive.</summary>
public static class TitleStatus
{
    /// <summary>The title was migrated: items and inventory rows exist now.</summary>
    public const string Migrated = "migrated";

    /// <summary>A dry run: the title would be migrated.</summary>
    public const string WouldMigrate = "would-migrate";

    /// <summary>Nothing to do: the inventory already holds the title from an earlier run.</summary>
    public const string AlreadyMigrated = "already-migrated";

    /// <summary>The title was left alone on purpose (see the reason).</summary>
    public const string Skipped = "skipped";

    /// <summary>The title could not be migrated (see the reason). The rest of the migration went on.</summary>
    public const string Failed = "failed";
}

/// <summary>The outcome for one title.</summary>
public sealed class TitleResult
{
    /// <summary>Gets or sets the Archiverr item key (<c>movies/Heat (1995)</c>, <c>series/Show/Season 2</c>).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the kind: movie, series, music.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets one of <see cref="TitleStatus"/>.</summary>
    public string Status { get; set; } = TitleStatus.Skipped;

    /// <summary>Gets or sets why, when the status is not plain success.</summary>
    public string? Reason { get; set; }

    /// <summary>Gets or sets the number of media files recorded in the inventory.</summary>
    public int Files { get; set; }

    /// <summary>Gets or sets the number of library items the title is carried by.</summary>
    public int Items { get; set; }

    /// <summary>Gets or sets the bytes of the media files and sidecars.</summary>
    public long Bytes { get; set; }

    /// <summary>Gets or sets how the library item was found: existing, provider-id, created, stale.</summary>
    public string? Match { get; set; }

    /// <summary>Gets or sets the warnings that do not fail the title (unparsed files, files left on LTS...).</summary>
    public List<string> Warnings { get; set; } = [];

    /// <summary>Gets a value indicating whether the title is in a state that lets its stub go.</summary>
    public bool IsDone => Status is TitleStatus.Migrated or TitleStatus.AlreadyMigrated or TitleStatus.WouldMigrate;
}

/// <summary>What happened to one stub library (an Archiverr stub root).</summary>
public sealed class StubLibraryResult
{
    /// <summary>Gets or sets the stub root (<c>/media/archived/movies</c>).</summary>
    public string Root { get; set; } = string.Empty;

    /// <summary>Gets or sets the category it holds.</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>Gets or sets the library it belongs to, if one has the path.</summary>
    public string? Library { get; set; }

    /// <summary>Gets or sets a value indicating whether the library path, the stub items and the stub folders were removed.</summary>
    public bool Removed { get; set; }

    /// <summary>Gets or sets the number of stub items found in the library.</summary>
    public int StubItems { get; set; }

    /// <summary>Gets or sets the number of stub folders found on disk.</summary>
    public int StubFolders { get; set; }

    /// <summary>
    /// Gets or sets the number of stub folders removed one by one because their title is migrated (or already on STS); in a dry run, the
    /// number that would be. A library goes as a whole only when every title of it is done.
    /// </summary>
    public int TitleStubsRemoved { get; set; }

    /// <summary>Gets or sets why it was kept (or would be removed in a dry run).</summary>
    public string? Reason { get; set; }
}

/// <summary>The one pass over the LTS disk (real runs only).</summary>
public sealed class LtsListingResult
{
    /// <summary>Gets or sets a value indicating whether the disk was read. Always false in a dry run.</summary>
    public bool Performed { get; set; }

    /// <summary>Gets or sets the directories listed.</summary>
    public int Directories { get; set; }

    /// <summary>Gets or sets the files found.</summary>
    public int Files { get; set; }

    /// <summary>Gets or sets the bytes of the files (from stat).</summary>
    public long Bytes { get; set; }

    /// <summary>Gets or sets how long it took.</summary>
    public double Seconds { get; set; }

    /// <summary>Gets or sets what a dry run says the real run needs to read.</summary>
    public int TitlesToList { get; set; }
}

/// <summary>The result of a run of the Archiverr migration.</summary>
public sealed class ArchiverrMigrationReport
{
    /// <summary>Gets or sets a value indicating whether this was a dry run (nothing written, LTS not touched).</summary>
    public bool DryRun { get; set; }

    /// <summary>Gets or sets a value indicating whether the migration ran at all.</summary>
    public bool Ran { get; set; }

    /// <summary>Gets or sets why it did not run (archive off, no database, already done).</summary>
    public string? NotRunReason { get; set; }

    /// <summary>Gets or sets when it started (UTC).</summary>
    public DateTime StartedAt { get; set; }

    /// <summary>Gets or sets when it ended (UTC).</summary>
    public DateTime FinishedAt { get; set; }

    /// <summary>Gets or sets the LTS pass.</summary>
    public LtsListingResult Lts { get; set; } = new();

    /// <summary>Gets or sets the per-title outcomes.</summary>
    public List<TitleResult> Titles { get; set; } = [];

    /// <summary>Gets or sets the stub libraries.</summary>
    public List<StubLibraryResult> StubLibraries { get; set; } = [];

    /// <summary>Gets or sets the things an administrator has to look at.</summary>
    public List<string> FollowUps { get; set; } = [];

    /// <summary>Gets or sets the number of episodes of earlier runs whose name was taken from release tags and was renamed (in a dry run, would be).</summary>
    public int EpisodeNamesRepaired { get; set; }

    /// <summary>Gets the number of titles migrated (or that would be).</summary>
    public int Migrated => Titles.Count(t => t.Status is TitleStatus.Migrated or TitleStatus.WouldMigrate);

    /// <summary>Gets the number of titles that were already migrated.</summary>
    public int AlreadyMigrated => Titles.Count(t => t.Status == TitleStatus.AlreadyMigrated);

    /// <summary>Gets the number of titles left alone.</summary>
    public int Skipped => Titles.Count(t => t.Status == TitleStatus.Skipped);

    /// <summary>Gets the number of titles that failed.</summary>
    public int Failed => Titles.Count(t => t.Status == TitleStatus.Failed);

    /// <summary>Gets the number of media files recorded.</summary>
    public int Files => Titles.Sum(t => t.Files);

    /// <summary>Gets the bytes of the media files recorded.</summary>
    public long Bytes => Titles.Sum(t => t.Bytes);
}
