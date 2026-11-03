using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Archive.Migration;
using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>Naming rules and the database reader, without a server.</summary>
public class ArchiverrMigrationUnitTests
{
    [Theory]
    [InlineData("Show S01E02.mkv", 1, 2, null)]
    [InlineData("Show.S01E02-E03.mkv", 1, 2, 3)]
    [InlineData("Show S01E02E03 Title.mkv", 1, 2, 3)]
    [InlineData("Show S03E10-11.mkv", 3, 10, 11)]
    [InlineData("show.s00e01.makingof.mkv", 0, 1, null)]
    [InlineData("Show 2x05.avi", 2, 5, null)]
    public void ParseEpisode_FindsSeasonEpisodeAndEnd(string file, int season, int episode, int? end)
    {
        var p = ArchiverrNaming.ParseEpisode(file);
        Assert.NotNull(p);
        Assert.Equal(season, p!.Value.Season);
        Assert.Equal(episode, p.Value.Episode);
        Assert.Equal(end, p.Value.EpisodeEnd);
    }

    [Fact]
    public void ParseEpisode_NoNumber_IsNull()
    {
        Assert.Null(ArchiverrNaming.ParseEpisode("Behind the scenes.mkv"));
        Assert.Equal(7, ArchiverrNaming.ParseEpisode("Show E07.mkv")!.Value.Episode);
        Assert.Null(ArchiverrNaming.ParseEpisode("Show E07.mkv")!.Value.Season);
    }

    [Theory]
    [InlineData("Season 1", 1)]
    [InlineData("Season 01", 1)]
    [InlineData("Saison 2", 2)]
    [InlineData("S03", 3)]
    [InlineData("Specials", 0)]
    [InlineData("Season 0", 0)]
    public void ParseSeasonIndex_MatchesArchiverrsSeasons(string name, int index)
        => Assert.Equal(index, ArchiverrNaming.ParseSeasonIndex(name));

    [Theory]
    [InlineData("Featurettes")]
    [InlineData("Seasons")]
    public void ParseSeasonIndex_OtherFolders_AreNotSeasons(string name)
        => Assert.Null(ArchiverrNaming.ParseSeasonIndex(name));

    [Fact]
    public void IsLegacyNested_OnlyASameNamedDirectory()
    {
        Assert.True(ArchiverrNaming.IsLegacyNested([("Heat (1995)", true)], "Heat (1995)"));
        Assert.True(ArchiverrNaming.IsLegacyNested([("Heat (1995)", true), (".archiverr-trash-x", true)], "Heat (1995)"));
        Assert.False(ArchiverrNaming.IsLegacyNested([("Heat (1995)", false)], "Heat (1995)")); // a file with that name
        Assert.False(ArchiverrNaming.IsLegacyNested([("Heat (1995)", true), ("poster.jpg", false)], "Heat (1995)"));
        Assert.False(ArchiverrNaming.IsLegacyNested([("Other", true)], "Heat (1995)"));
    }

    [Fact]
    public void StubName_DropsTheVideoExtension()
    {
        Assert.Equal("The Dictator (2012)", ArchiverrNaming.StubName("The Dictator (2012).mkv"));
        Assert.Equal("1917 (2019)", ArchiverrNaming.StubName("1917 (2019)"));
        Assert.Equal("Mr. Robot", ArchiverrNaming.StubName("Mr. Robot"));
    }

    [Fact]
    public async Task ReadsTheRealSubset()
    {
        var path = Path.Combine(Path.GetTempPath(), "archiverr-unit-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={path}"))
            {
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = ArchiverrFixtures.SubsetSql;
                await cmd.ExecuteNonQueryAsync();
            }

            SqliteConnection.ClearAllPools();
            var data = ArchiverrDatabase.Read(path);
            Assert.Equal(3, data.ArchivedItems.Count);
            Assert.Equal(11, data.Index.Count);
            Assert.Equal(12, data.Meta.Count);
            Assert.Equal(["series/Paw Patrol", "series/Paw Patrol"], data.Index.Where(r => r.Parent is not null).Select(r => r.Parent!).ToArray());
            var harry = data.Meta["movies/Harry Potter and the Philosopher's Stone (2001)"];
            Assert.Equal("671", harry.ProviderIds["Tmdb"]);
            Assert.Equal("tt0241527", harry.ProviderIds["Imdb"]);
            Assert.Equal(2001, harry.Year);
            Assert.Equal(152, harry.RuntimeMinutes);
            Assert.NotEmpty(harry.Studios);
            Assert.Equal(new DateTime(2001, 11, 16, 0, 0, 0, DateTimeKind.Utc), harry.PremiereDate);
            Assert.Empty(data.Meta["movies/0.5 mm (2014)"].ProviderIds);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ParseMeta_CorruptJson_GivesEmptyMetadata()
    {
        var meta = ArchiverrDatabase.ParseMeta("{not json");
        Assert.Null(meta.Title);
        Assert.Empty(meta.ProviderIds);
    }
}

/// <summary>Conflicts, unparseable names, a metadata refresh, and the cases where the migration must not run.</summary>
[Collection("Archive")]
public sealed class ArchiverrMigrationEdgeTests : ArchiveTestBase, IClassFixture<ArchiverrMigrationFactory>
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private readonly ArchiverrMigrationFactory _m;

    public ArchiverrMigrationEdgeTests(ArchiverrMigrationFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
        _m = factory;
    }

    private ArchiverrMigrationService Migration => _f.Services.GetRequiredService<ArchiverrMigrationService>();

    [Fact]
    public async Task Conflicts_AreSkipped_Refresh_NeverReadsLts_AndMissingDatabaseDoesNotRun()
    {
        var client = await ClientAsync();
        var movies = await AddLibraryAsync("movies", CollectionTypeOptions.movies, "Movie");
        var series = await AddLibraryAsync("series", CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
        var stubMovies = Path.Combine(_f.Sts, "archived", "movies");
        Directory.CreateDirectory(stubMovies);
        Library.AddMediaPath("movies", new MediaBrowser.Model.Configuration.MediaPathInfo(stubMovies));

        // a title that is on STS (a downloader brought it back) and on LTS
        var both = Fake(Path.Combine(movies, "Both (2020)", "Both (2020).mkv"), 1111);
        Fake(Path.Combine(series, "Live Show", "Season 1", "Live Show S01E01.mkv"), 999); // a library with no live title has no folder item for the scanner to add to
        await ScanAsync();
        var bothId = Library.FindByPath(both, false)!.Id;
        Fake(Path.Combine(_f.Lts, "movies", "Both (2020)", "Both (2020).mkv"), 2222);
        Fake(Path.Combine(_f.Lts, "movies", "Fresh (2021)", "Fresh (2021).mkv"), 3333);
        Fake(Path.Combine(_f.Lts, "series", "Fresh Show", "Season 1", "Fresh Show S01E01.mkv"), 4001);
        Fake(Path.Combine(_f.Lts, "series", "Fresh Show", "Season 1", "Fresh Show S01E02-E03.mkv"), 4002);
        Fake(Path.Combine(_f.Lts, "series", "Fresh Show", "Season 1", "bonus clip.mkv"), 4003);
        Fake(Path.Combine(_f.Lts, "series", "Fresh Show", "Featurettes", "making of.mkv"), 4004);

        Directory.CreateDirectory(Path.GetDirectoryName(_m.DbPath)!);
        using (var conn = new SqliteConnection($"Data Source={_m.DbPath}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE archived_items (item TEXT PRIMARY KEY, archived_at TEXT NOT NULL);
                CREATE TABLE archive_index (item TEXT PRIMARY KEY, parent TEXT, archived_at TEXT NOT NULL, bytes INTEGER);
                CREATE TABLE item_meta (item TEXT PRIMARY KEY, json TEXT NOT NULL, poster TEXT, source TEXT NOT NULL, updated_at INTEGER NOT NULL);
                INSERT INTO archive_index VALUES ('movies/Both (2020)', NULL, '2026-01-01T00:00:00Z', NULL);
                INSERT INTO archive_index VALUES ('movies/Fresh (2021)', NULL, '2026-01-02T00:00:00Z', NULL);
                INSERT INTO archive_index VALUES ('series/Fresh Show', NULL, '2026-01-03T00:00:00Z', NULL);
                INSERT INTO archive_index VALUES ('music/Some Artist', NULL, '2026-01-04T00:00:00Z', NULL);
                INSERT INTO item_meta VALUES ('movies/Fresh (2021)', '{"title":"Fresh","year":2021,"type":"movie","overview":"Fresh overview","genres":["Drama"],"rating":7.5,"officialRating":"PG","runtimeMinutes":101}', NULL, 'lookup', 0);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        var options = new ArchiverrMigrationOptions { DatabasePath = _m.DbPath, StubRoots = [stubMovies], RefreshMetadata = true, ProbeMedia = false };

        // no database, no run
        var none = await Migration.RunAsync(new ArchiverrMigrationOptions { DatabasePath = Path.Combine(_f.Root, "nope.db") }, false, CancellationToken.None);
        Assert.False(none.Ran);
        Assert.Contains("does not exist", none.NotRunReason, StringComparison.Ordinal);
        Assert.False(Migration.HasMarker());

        var ltsFiles = Directory.EnumerateFiles(_f.Lts, "*", SearchOption.AllDirectories).ToArray();
        using (var atime = new AtimeWatch(ltsFiles, _f.Lts))
        {
            var dry = await Migration.RunAsync(options, true, CancellationToken.None);
            Assert.True(dry.Ran);
            atime.AssertUntouched();
            Assert.Equal(TitleStatus.WouldMigrate, dry.Titles.Single(t => t.Key == "movies/Fresh (2021)").Status);
        }

        _f.Log.Reset();
        ProbeStubEncoder.Reset();
        var report = await Migration.RunAsync(options, false, CancellationToken.None);
        _out.WriteLine(JsonSerializer.Serialize(report, IndentedJson));
        Assert.Empty(_f.Log.LtsHits); // not even the metadata refresh looked at LTS
        Assert.Equal(0, _f.Log.Probes);

        // the title that is on both disks is left alone
        var conflict = report.Titles.Single(t => t.Key == "movies/Both (2020)");
        Assert.Equal(TitleStatus.Skipped, conflict.Status);
        Assert.Contains("two copies", conflict.Reason, StringComparison.Ordinal);
        Assert.Null(Inventory.GetByItem(bothId));
        Assert.Equal(both, Library.GetItemById(bothId)!.Path);

        // music is not migrated
        Assert.Equal(TitleStatus.Skipped, report.Titles.Single(t => t.Key == "music/Some Artist").Status);

        // a movie created from item_meta alone
        var fresh = Assert.IsType<Movie>(Library.GetItemById(Library.GetNewItemId(Path.Combine(movies, "Fresh (2021)", "Fresh (2021).mkv"), typeof(Movie))));
        Assert.Equal("Fresh", fresh.Name);
        Assert.Equal("Fresh overview", fresh.Overview);
        Assert.Equal(["Drama"], fresh.Genres);
        Assert.Equal(7.5f, fresh.CommunityRating);
        Assert.Equal(TimeSpan.FromMinutes(101).Ticks, fresh.RunTimeTicks);
        Assert.Equal(new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), fresh.DateCreated.ToUniversalTime());
        Assert.StartsWith(_f.Lts, fresh.Path, StringComparison.Ordinal);

        // an item that lacks streams (no probe ran) plays: PlaybackInfo does not 500, the stream is the LTS bytes
        Assert.Empty(_f.Services.GetRequiredService<MediaBrowser.Controller.Persistence.IMediaStreamRepository>().GetMediaStreams(new MediaBrowser.Controller.Persistence.MediaStreamQuery { ItemId = fresh.Id }));
        var userId = await UserIdAsync(client);
        using (var info = JsonDocument.Parse(await GetAsync(client, $"Items/{fresh.Id}/PlaybackInfo?userId={userId}")))
        {
            var source = info.RootElement.GetProperty("MediaSources")[0];
            Assert.Equal(fresh.Path, source.GetProperty("Path").GetString());
            using var bytes = await client.GetAsync($"Videos/{fresh.Id}/stream?static=true&mediaSourceId={source.GetProperty("Id").GetString()}");
            Assert.Equal(System.Net.HttpStatusCode.OK, bytes.StatusCode);
            Assert.Equal(await File.ReadAllBytesAsync(fresh.Path), await bytes.Content.ReadAsByteArrayAsync());
        }

        Assert.DoesNotContain(ProbeStubEncoder.Probed, p => p.StartsWith(_f.Lts, StringComparison.Ordinal)); // ProbeMedia=false: nothing probed, not at playback either

        // a series with an unparseable file and a folder that is not a season
        var show = Assert.IsType<Series>(Library.FindByPath(Path.Combine(series, "Fresh Show"), true));
        var eps = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode], AncestorIds = [show.Id], DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(true) }).OfType<Episode>().OrderBy(e => e.IndexNumber).ToList();
        Assert.Equal([1, 2], eps.Select(e => e.IndexNumber!.Value).ToArray());
        Assert.Equal(3, eps[1].IndexNumberEnd);
        var showResult = report.Titles.Single(t => t.Key == "series/Fresh Show");
        Assert.Equal(TitleStatus.Migrated, showResult.Status);
        Assert.Contains(showResult.Warnings, w => w.Contains("bonus clip.mkv", StringComparison.Ordinal));
        Assert.Contains(showResult.Warnings, w => w.Contains("Featurettes", StringComparison.Ordinal));
        Assert.Equal(2, showResult.Files);

        // nothing but the stubs' library is configured: the one stub root has no stub of "Fresh", and is kept because of the conflict
        var stub = Assert.Single(report.StubLibraries);
        Assert.False(stub.Removed);
        Assert.Contains("not migrated", stub.Reason, StringComparison.Ordinal);
        Assert.True(Migration.HasMarker());

        // a full scan keeps everything and still never reads LTS
        _f.Log.Reset();
        await ScanAsync();
        Assert.Empty(_f.Log.LtsHits);
        Assert.NotNull(Library.GetItemById(fresh.Id));
        Assert.NotNull(Library.GetItemById(eps[0].Id));
    }
}
