using System;
using Jellyboost.Data.Entities;
using Jellyboost.Data.Entities.Discover;
using Microsoft.EntityFrameworkCore;

namespace Jellyboost.Data;

/// <summary>
/// The Jellyboost database (<c>jellyboost.db</c>), kept apart from Jellyfin's own <c>jellyfin.db</c>.
/// Each Jellyboost feature adds its entities under <c>Entities/&lt;Feature&gt;</c> and an
/// <see cref="IEntityTypeConfiguration{TEntity}"/> under <c>ModelConfiguration</c>; configurations are picked up
/// automatically, so extending the schema never touches this class beyond a new <see cref="DbSet{TEntity}"/>.
/// </summary>
public class JellyboostDbContext : DbContext
{
    /// <summary>
    /// Initializes a new instance of the <see cref="JellyboostDbContext"/> class.
    /// </summary>
    /// <param name="options">The context options.</param>
    public JellyboostDbContext(DbContextOptions<JellyboostDbContext> options)
        : base(options)
    {
    }

    /// <summary>Gets the one-time imports that have been done.</summary>
    public DbSet<ImportMarker> ImportMarkers => Set<ImportMarker>();

    /// <summary>Gets the Netflix title to TMDB id matches.</summary>
    public DbSet<DiscoverTitleMapEntry> DiscoverTitleMap => Set<DiscoverTitleMapEntry>();

    /// <summary>Gets the header of the last Netflix Top 10 snapshot (at most one row).</summary>
    public DbSet<DiscoverTop10> DiscoverTop10 => Set<DiscoverTop10>();

    /// <summary>Gets the entries of the last Netflix Top 10 snapshot.</summary>
    public DbSet<DiscoverTop10Entry> DiscoverTop10Entries => Set<DiscoverTop10Entry>();

    /// <summary>Gets who requested what through Discover.</summary>
    public DbSet<DiscoverRequest> DiscoverRequests => Set<DiscoverRequest>();

    /// <summary>Gets the catalogue snapshot run state (at most one row).</summary>
    public DbSet<DiscoverCatalogState> DiscoverCatalogState => Set<DiscoverCatalogState>();

    /// <summary>Gets the date of the baseline snapshot of each catalogue.</summary>
    public DbSet<DiscoverCatalogBaseline> DiscoverCatalogBaselines => Set<DiscoverCatalogBaseline>();

    /// <summary>Gets the first-seen date of each title of each catalogue.</summary>
    public DbSet<DiscoverCatalogSeen> DiscoverCatalogSeen => Set<DiscoverCatalogSeen>();

    /// <summary>Gets each user's last "Recommended for you" lists.</summary>
    public DbSet<DiscoverForYou> DiscoverForYou => Set<DiscoverForYou>();

    /// <summary>Gets the archive inventory: one row per media file and the tier it is served from.</summary>
    public DbSet<StorageTier> StorageTiers => Set<StorageTier>();

    /// <summary>Gets the pending deletions of files on LTS, run by the mover when the disk is awake.</summary>
    public DbSet<LtsDeleteRequest> LtsDeleteRequests => Set<LtsDeleteRequest>();

    /// <summary>Gets the archive jobs: persistent moves of one media file between STS and LTS.</summary>
    public DbSet<ArchiveJob> ArchiveJobs => Set<ArchiveJob>();

    /// <summary>Gets the manual "mark as played" records, so the archive policy can tell them from real plays.</summary>
    public DbSet<PlayedMark> PlayedMarks => Set<PlayedMark>();

    /// <summary>Gets the "Leaving Jellyboost soon" notices of the automatic pruning, and the audit log of what became of them.</summary>
    public DbSet<PruneNotice> PruneNotices => Set<PruneNotice>();

    /// <summary>Gets the titles the automatic pruning must never delete ("Keep forever").</summary>
    public DbSet<PruneKeepForever> PruneKeepForever => Set<PruneKeepForever>();

    /// <summary>Gets the searches for a better version that wait for their files to be ready.</summary>
    public DbSet<ReleasesPendingSearch> ReleasesPendingSearches => Set<ReleasesPendingSearch>();

    /// <summary>Gets the cached original languages of titles, as the arrs say them.</summary>
    public DbSet<ReleasesTitleLanguage> ReleasesTitleLanguages => Set<ReleasesTitleLanguage>();

    /// <summary>Gets the languages of each person: metadata language and the languages they understand (no row: neither set).</summary>
    public DbSet<UserLanguage> UserLanguages => Set<UserLanguage>();

    /// <summary>Gets the translated titles, overviews and taglines from TMDB, per item and wanted language.</summary>
    public DbSet<ItemTranslation> ItemTranslations => Set<ItemTranslation>();

    /// <summary>Gets the names of TMDB genres per language (the wanted languages and the library languages).</summary>
    public DbSet<GenreTranslation> GenreTranslations => Set<GenreTranslation>();

    /// <summary>Gets the images of items in other languages than their library's (<see cref="ItemLanguageImage"/>).</summary>
    public DbSet<ItemLanguageImage> ItemLanguageImages => Set<ItemLanguageImage>();

    /// <summary>Gets the line counts of embedded text subtitles.</summary>
    public DbSet<SubtitleLineCount> SubtitleLineCounts => Set<SubtitleLineCount>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(JellyboostDbContext).Assembly);
        base.OnModelCreating(modelBuilder);
    }

    /// <inheritdoc />
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        // SQLite keeps no DateTime kind: always store and read UTC
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
        base.ConfigureConventions(configurationBuilder);
    }
}
