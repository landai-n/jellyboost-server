using System.Reflection;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Archive.Migration;
using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>Episode titles from file names with release tags.</summary>
public class ArchiverrEpisodeTitleUnitTests
{
    [Theory]
    [InlineData("Silo.S02E01.MULTi.1080p.WEB.H264-FW.mkv", 1, "Episode 1")]
    [InlineData("Show.S01E03.MULTi.1080p.WEB.H265-FW.mkv", 3, "Episode 3")]
    [InlineData("Show.S01E02.The.Pilot.1080p.WEB.mkv", 2, "The Pilot")]
    [InlineData("Show - S01E03 - Title Here [VOSTFR].mkv", 3, "Title Here")]
    [InlineData("Show.S01E04.FRENCH.720p.HDTV.x264-LOL.mkv", 4, "Episode 4")]
    [InlineData("Show.S01E05.The.Long.Night.TRUEFRENCH.1080p.BluRay.DDP5.1.HEVC-GRP.mkv", 5, "The Long Night")]
    [InlineData("Show.S01E06.Pilot.2160p.UHD.HDR10.WEB-DL.H.265.Atmos-NTb.mkv", 6, "Pilot")]
    [InlineData("Show.S01E07.VOSTFR.WEB.mkv", 7, "Episode 7")]
    [InlineData("Show.S01E08.REPACK.1080p.WEB.H264-FW.mkv", 8, "Episode 8")]
    [InlineData("Show.S01E09.AAC.2.0.10bit.mkv", 9, "Episode 9")]
    [InlineData("Show S01E10 Title (Part 1) [1080p].mkv", 10, "Title (Part 1)")]
    [InlineData("Show.S01E11.The.French.Connection.mkv", 11, "The French Connection")]
    [InlineData("Show.S01E12.mkv", 12, "Episode 12")]
    [InlineData("Squid Game S01E01 Red Light, Green Light.mkv", 1, "Red Light, Green Light")]
    public void EpisodeTitle_DropsReleaseNoise(string file, int episode, string expected)
        => Assert.Equal(expected, ArchiverrNaming.EpisodeTitle(file, episode));

    [Fact]
    public void LegacyEpisodeTitle_IsWhatTheEarlyRunsStored()
    {
        Assert.Equal("MULTi 1080p WEB H264-FW", ArchiverrNaming.LegacyEpisodeTitle("Silo.S02E01.MULTi.1080p.WEB.H264-FW.mkv", 1));
        Assert.Equal("The Pilot 1080p WEB", ArchiverrNaming.LegacyEpisodeTitle("Show.S01E02.The.Pilot.1080p.WEB.mkv", 2));
        Assert.Equal("Episode 3", ArchiverrNaming.LegacyEpisodeTitle("Show.S01E03.1080p.mkv", 3));
    }

    [Fact]
    public void SeasonFolderName_IsTwoDigits() => Assert.Equal("Season 02", ArchiverrNaming.SeasonFolderName(2));
}

/// <summary>
/// The five problems of the first live run in one world: stubs of migrated titles go one by one, episodes without a season folder,
/// seasons whose files carry no episode number, and a failed show that must not leave an empty folder.
/// </summary>
[Collection("Archive")]
public sealed class ArchiverrMigrationFixTests : ArchiveTestBase, IClassFixture<ArchiverrMigrationFactory>
{
    private const string SiloName = "Silo.S02E01.MULTi.1080p.WEB.H264-FW.mkv";
    private const string Raws870 = "[NanakoRaws] Doraemon (2005) - 870 (TV Asahi 1080p HDTV AAC).mkv";
    private const string Raws900 = "[NanakoRaws] Doraemon (2005) - 900 (TV Asahi 1080p HDTV AAC).mkv";

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private readonly ArchiverrMigrationFactory _m;

    public ArchiverrMigrationFixTests(ArchiverrMigrationFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
        _m = factory;
    }

    private string LiveMovies => Path.Combine(_f.Sts, "movies");

    private string LiveSeries => Path.Combine(_f.Sts, "series");

    private string StubMovies => Path.Combine(_f.Sts, "archived", "movies");

    private string StubSeries => Path.Combine(_f.Sts, "archived", "series");

    private ArchiverrMigrationService Migration => _f.Services.GetRequiredService<ArchiverrMigrationService>();

    private string Lts(params string[] parts) => Path.Combine([_f.Lts, .. parts]);

    [Fact]
    public async Task StubsGoPerTitle_LooseEpisodesAreFiled_UnnumberedSeasonsAreSkipped_FailedShowsLeaveNothing()
    {
        await ClientAsync();
        await AddLibraryAsync("movies", CollectionTypeOptions.movies, "Movie");
        await AddLibraryAsync("series", CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
        Directory.CreateDirectory(StubMovies);
        Directory.CreateDirectory(StubSeries);
        Library.AddMediaPath("movies", new MediaBrowser.Model.Configuration.MediaPathInfo(StubMovies));
        Library.AddMediaPath("series", new MediaBrowser.Model.Configuration.MediaPathInfo(StubSeries));

        // live: a library needs a live title before it has a folder item; Gamma is on STS and on LTS
        Fake(Path.Combine(LiveMovies, "Control (2000)", "Control (2000).mkv"), 1500);
        Fake(Path.Combine(LiveMovies, "Gamma (2019)", "Gamma (2019).mkv"), 1600);
        Fake(Path.Combine(LiveSeries, "Live Show", "Season 1", "Live Show S01E01.mkv"), 999);
        await ScanAsync();

        // the archive disk
        Fake(Lts("movies", "Alpha (2020)", "Alpha (2020).mkv"), 2000);
        Fake(Lts("movies", "Gamma (2019)", "Gamma (2019).mkv"), 2100);
        Fake(Lts("series", "Silo", SiloName), 3001);
        Fake(Lts("series", "Silo", "Silo.S02E01.MULTi.1080p.WEB.H264-FW.fr.srt"), 30);
        Fake(Lts("series", "Silo", "Silo.S02E02.The.Pilot.1080p.WEB.mkv"), 3002);
        Fake(Lts("series", "Silo", "Silo.S01E03.mkv"), 3003); // loose, and the show has a Season 1 folder
        Fake(Lts("series", "Silo", "Season 1", "Silo.S01E01.mkv"), 3004);
        Fake(Lts("series", "Silo", "poster.jpg"), 100);
        Fake(Lts("series", "Doraemon (2005)", "Season 1", "Doraemon S01E01.mkv"), 4001);
        Fake(Lts("series", "Doraemon (2005)", "Season 18", Raws870), 4002);
        Fake(Lts("series", "Doraemon (2005)", "Season 20", Raws900), 4003);
        Fake(Lts("series", "Empty Show", "Season 1", "Empty Show - 05 [1080p].mkv"), 5001);

        // Archiverr's stubs
        foreach (var movie in new[] { "Alpha (2020)", "Beta (2021)", "Gamma (2019)" })
        {
            WriteStubMovie(movie);
        }

        Directory.CreateDirectory(Path.Combine(StubMovies, "Not A Stub"));
        await File.WriteAllTextAsync(Path.Combine(StubMovies, "Not A Stub", "readme.txt"), "someone else's");
        foreach (var show in new[] { "Silo", "Doraemon (2005)", "Empty Show" })
        {
            WriteStubSeries(show);
        }

        await ScanAsync();
        Assert.NotNull(Library.FindByPath(Path.Combine(StubMovies, "Alpha (2020)", "Alpha (2020).strm"), false));
        Assert.NotNull(Library.FindByPath(Path.Combine(StubSeries, "Silo"), true));

        await WriteDatabaseAsync();
        var ltsBefore = Directory.EnumerateFiles(_f.Lts, "*", SearchOption.AllDirectories).Order().ToArray();
        var options = new ArchiverrMigrationOptions { DatabasePath = _m.DbPath, StubRoots = [StubMovies, StubSeries], RefreshMetadata = false, ProbeMedia = false };

        // ------------------------------------------------------------------ dry run: reports the stubs it would remove, changes nothing
        var dry = await Migration.RunAsync(options, true, CancellationToken.None);
        Assert.True(dry.Ran);
        Assert.Equal(3, dry.StubLibraries.Single(s => s.Category == "movies").TitleStubsRemoved); // as far as a dry run knows all three would be migrated
        Assert.True(Directory.Exists(Path.Combine(StubMovies, "Alpha (2020)")));
        Assert.True(Directory.Exists(Path.Combine(StubSeries, "Silo")));
        Assert.False(Directory.Exists(Path.Combine(LiveSeries, "Silo")));
        Assert.Empty(Inventory.All());

        // ------------------------------------------------------------------ the real run
        _f.Log.Reset();
        var report = await Migration.RunAsync(options, false, CancellationToken.None);
        _out.WriteLine(JsonSerializer.Serialize(report, IndentedJson));
        Assert.Empty(_f.Log.LtsHits);
        Assert.Equal(ltsBefore, Directory.EnumerateFiles(_f.Lts, "*", SearchOption.AllDirectories).Order().ToArray()); // nothing on LTS moved or was renamed

        // --- (3) stubs go title by title
        Assert.Equal(TitleStatus.Migrated, report.Titles.Single(t => t.Key == "movies/Alpha (2020)").Status);
        Assert.Equal(TitleStatus.Failed, report.Titles.Single(t => t.Key == "movies/Beta (2021)").Status); // nothing on LTS
        Assert.Equal(TitleStatus.Skipped, report.Titles.Single(t => t.Key == "movies/Gamma (2019)").Status); // on STS already
        Assert.False(Directory.Exists(Path.Combine(StubMovies, "Alpha (2020)")));
        Assert.Null(Library.FindByPath(Path.Combine(StubMovies, "Alpha (2020)", "Alpha (2020).strm"), false));
        Assert.False(Directory.Exists(Path.Combine(StubMovies, "Gamma (2019)")));
        Assert.Null(Library.FindByPath(Path.Combine(StubMovies, "Gamma (2019)", "Gamma (2019).strm"), false));
        Assert.True(Directory.Exists(Path.Combine(StubMovies, "Beta (2021)"))); // failed: keeps its stub
        Assert.NotNull(Library.FindByPath(Path.Combine(StubMovies, "Beta (2021)", "Beta (2021).strm"), false));
        Assert.True(Directory.Exists(Path.Combine(StubMovies, "Not A Stub")));
        var movieStubs = report.StubLibraries.Single(s => s.Category == "movies");
        Assert.False(movieStubs.Removed);
        Assert.Equal(2, movieStubs.TitleStubsRemoved);
        Assert.True(File.Exists(Path.Combine(LiveMovies, "Gamma (2019)", "Gamma (2019).mkv"))); // the live copy is untouched
        var alphaId = Library.GetNewItemId(Path.Combine(LiveMovies, "Alpha (2020)", "Alpha (2020).mkv"), typeof(Movie));
        Assert.Equal(StorageTier.Lts, Inventory.GetByItem(alphaId)!.Tier);
        Assert.NotNull(Library.GetItemById(alphaId));

        // --- (4) loose episodes: filed under a made-up STS season, untouched on LTS
        var silo = Assert.IsType<Series>(Library.FindByPath(Path.Combine(LiveSeries, "Silo"), true));
        var siloResult = report.Titles.Single(t => t.Key == "series/Silo");
        Assert.Equal(TitleStatus.Migrated, siloResult.Status);
        Assert.Equal(4, siloResult.Files);
        var siloEps = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode], AncestorIds = [silo.Id], DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(true) }).OfType<Episode>().OrderBy(e => e.ParentIndexNumber).ThenBy(e => e.IndexNumber).ToList();
        Assert.Equal([(1, 1), (1, 3), (2, 1), (2, 2)], siloEps.Select(e => (e.ParentIndexNumber!.Value, e.IndexNumber!.Value)).ToArray());
        var s2e1 = siloEps.Single(e => e.ParentIndexNumber == 2 && e.IndexNumber == 1);
        var s2e1Row = Inventory.GetByItem(s2e1.Id)!;
        Assert.Equal(Lts("series", "Silo", SiloName), s2e1Row.LtsPath); // the file where it is
        Assert.Equal(Path.Combine(LiveSeries, "Silo", "Season 02", SiloName), s2e1Row.StsPath); // the season folder is Jellyfin's convention
        Assert.Equal(s2e1Row.LtsPath, s2e1.Path);
        var pair = Assert.Single(Inventory.GetSidecars(s2e1Row));
        Assert.Equal(Lts("series", "Silo", "Silo.S02E01.MULTi.1080p.WEB.H264-FW.fr.srt"), pair.Lts);
        Assert.Equal(Path.Combine(LiveSeries, "Silo", "Season 02", "Silo.S02E01.MULTi.1080p.WEB.H264-FW.fr.srt"), pair.Sts);
        Assert.Equal(2, Assert.IsType<Season>(Library.GetItemById(s2e1.SeasonId)).IndexNumber);
        Assert.Equal([".jellyboost"], Directory.EnumerateFileSystemEntries(Path.Combine(LiveSeries, "Silo", "Season 02")).Select(f => Path.GetFileName(f)!).ToArray());
        var s1e3 = siloEps.Single(e => e.ParentIndexNumber == 1 && e.IndexNumber == 3);
        Assert.Equal(Path.Combine(LiveSeries, "Silo", "Season 1", "Silo.S01E03.mkv"), Inventory.GetByItem(s1e3.Id)!.StsPath); // joins the folder that exists
        Assert.Equal(siloEps.Single(e => e.IndexNumber == 1 && e.ParentIndexNumber == 1).SeasonId, s1e3.SeasonId);
        Assert.False(Directory.Exists(Path.Combine(LiveSeries, "Silo", "Season 2")));
        Assert.All(siloEps, e => Assert.True(Inventory.IsArchivedPath(e.Path)));

        // --- (1) the title does not come from the release tags
        Assert.Equal("Episode 1", s2e1.Name);
        Assert.Equal("The Pilot", siloEps.Single(e => e.ParentIndexNumber == 2 && e.IndexNumber == 2).Name);

        // --- (5) seasons without an episode number are skipped, the show goes on
        var dora = report.Titles.Single(t => t.Key == "series/Doraemon (2005)");
        Assert.Equal(TitleStatus.Migrated, dora.Status);
        Assert.Equal(1, dora.Files);
        Assert.Contains(dora.Warnings, w => w.Contains("Season 18", StringComparison.Ordinal) && w.Contains("rename these files, e.g. with Sonarr", StringComparison.Ordinal) && w.Contains("870", StringComparison.Ordinal));
        Assert.Contains(dora.Warnings, w => w.Contains("Season 20", StringComparison.Ordinal));
        Assert.Contains(report.FollowUps, f => f.Contains("rename these files, e.g. with Sonarr", StringComparison.Ordinal));
        Assert.True(Directory.Exists(Path.Combine(LiveSeries, "Doraemon (2005)", "Season 1")));
        Assert.False(Directory.Exists(Path.Combine(LiveSeries, "Doraemon (2005)", "Season 18")));
        Assert.False(Directory.Exists(Path.Combine(LiveSeries, "Doraemon (2005)", "Season 20")));
        var doraSeries = Assert.IsType<Series>(Library.FindByPath(Path.Combine(LiveSeries, "Doraemon (2005)"), true));
        Assert.Single(Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Season], ParentId = doraSeries.Id, DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(false) }));

        // --- (6) a show that cannot migrate leaves no folder and no item, and keeps its stub
        var empty = report.Titles.Single(t => t.Key == "series/Empty Show");
        Assert.Equal(TitleStatus.Failed, empty.Status);
        Assert.False(Directory.Exists(Path.Combine(LiveSeries, "Empty Show")));
        Assert.Null(Library.FindByPath(Path.Combine(LiveSeries, "Empty Show"), true));
        Assert.True(Directory.Exists(Path.Combine(StubSeries, "Empty Show")));
        Assert.NotNull(Library.FindByPath(Path.Combine(StubSeries, "Empty Show"), true));
        Assert.True(Directory.Exists(Path.Combine(LiveSeries, "Live Show", "Season 1"))); // the folders that were there are not touched

        // the stubs of the shows that migrated are gone, the failed one stays
        Assert.False(Directory.Exists(Path.Combine(StubSeries, "Silo")));
        Assert.Null(Library.FindByPath(Path.Combine(StubSeries, "Silo"), true));
        Assert.False(Directory.Exists(Path.Combine(StubSeries, "Doraemon (2005)")));
        var seriesStubs = report.StubLibraries.Single(s => s.Category == "series");
        Assert.False(seriesStubs.Removed);
        Assert.Equal(2, seriesStubs.TitleStubsRemoved);

        // a scan keeps all of it, and never reads LTS
        var episodes = CountEpisodes();
        _f.Log.Reset();
        await ScanAsync();
        Assert.Empty(_f.Log.LtsHits);
        Assert.Equal(episodes, CountEpisodes());
        Assert.NotNull(Library.GetItemById(s2e1.Id));

        // ------------------------------------------------------------------ a restore puts the loose episode in the STS season folder
        await Archive.RestoreFileAsync(s2e1Row.FileId, CancellationToken.None);
        await WaitUntilAsync(() => Inventory.GetByItem(s2e1.Id)!.Tier == StorageTier.Sts, "the restore to drain");
        var restored = Path.Combine(LiveSeries, "Silo", "Season 02", SiloName);
        Assert.True(File.Exists(restored));
        Assert.True(File.Exists(Path.Combine(LiveSeries, "Silo", "Season 02", "Silo.S02E01.MULTi.1080p.WEB.H264-FW.fr.srt")));
        Assert.Equal(restored, Library.GetItemById(s2e1.Id)!.Path);

        // ------------------------------------------------------------------ re-run: Beta now has its file, and the stubs of titles migrated earlier are cleaned
        WriteStubMovie("Late (2018)"); // a stub of a title that an earlier run migrated; the inventory knows it
        Fake(Lts("movies", "Beta (2021)", "Beta (2021).mkv"), 2500);
        await ScanAsync();
        var lateFile = Path.Combine(LiveMovies, "Late (2018)", "Late (2018).mkv");
        var lateId = Library.GetNewItemId(lateFile, typeof(Movie));
        Fake(Lts("movies", "Late (2018)", "Late (2018).mkv"), 2600);
        await Inventory.UpsertAsync(
            new StorageTier { FileId = lateId, ItemIds = JsonSerializer.Serialize(new[] { lateId }), Tier = StorageTier.Lts, StsPath = lateFile, LtsPath = Lts("movies", "Late (2018)", "Late (2018).mkv"), Sidecars = "[]", Bytes = 2600, MovedAt = DateTime.UtcNow },
            CancellationToken.None);
        await AppendIndexAsync("movies/Late (2018)");
        var again = await Migration.RunAsync(options, false, CancellationToken.None);
        _out.WriteLine(JsonSerializer.Serialize(again, IndentedJson));
        Assert.Equal(TitleStatus.AlreadyMigrated, again.Titles.Single(t => t.Key == "movies/Late (2018)").Status);
        Assert.False(Directory.Exists(Path.Combine(StubMovies, "Late (2018)")));
        Assert.False(Directory.Exists(Path.Combine(StubMovies, "Beta (2021)")));
        Assert.Equal(TitleStatus.Migrated, again.Titles.Single(t => t.Key == "movies/Beta (2021)").Status);
    }

    private int CountEpisodes()
        => Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode], Recursive = true, DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(false) }).Count;

    private async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(100);
        }

        Assert.True(condition(), "timed out waiting for " + what);
    }

    private async Task WriteDatabaseAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_m.DbPath)!);
        using (var conn = new SqliteConnection($"Data Source={_m.DbPath}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE archived_items (item TEXT PRIMARY KEY, archived_at TEXT NOT NULL);
                CREATE TABLE archive_index (item TEXT PRIMARY KEY, parent TEXT, archived_at TEXT NOT NULL, bytes INTEGER);
                CREATE TABLE item_meta (item TEXT PRIMARY KEY, json TEXT NOT NULL, poster TEXT, source TEXT NOT NULL, updated_at INTEGER NOT NULL);
                INSERT INTO archive_index VALUES ('movies/Alpha (2020)', NULL, '2026-01-01T00:00:00Z', NULL);
                INSERT INTO archive_index VALUES ('movies/Beta (2021)', NULL, '2026-01-01T00:00:00Z', NULL);
                INSERT INTO archive_index VALUES ('movies/Gamma (2019)', NULL, '2026-01-01T00:00:00Z', NULL);
                INSERT INTO archive_index VALUES ('series/Silo', NULL, '2026-01-02T00:00:00Z', NULL);
                INSERT INTO archive_index VALUES ('series/Doraemon (2005)', NULL, '2026-01-02T00:00:00Z', NULL);
                INSERT INTO archive_index VALUES ('series/Empty Show', NULL, '2026-01-02T00:00:00Z', NULL);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    private async Task AppendIndexAsync(string item)
    {
        using (var conn = new SqliteConnection($"Data Source={_m.DbPath}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO archive_index VALUES ($item, NULL, '2026-01-03T00:00:00Z', NULL)";
            cmd.Parameters.AddWithValue("$item", item);
            await cmd.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    private void WriteStubMovie(string name)
    {
        var dir = Path.Combine(StubMovies, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".nfo"), $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><movie><title>{name}</title></movie>");
        File.WriteAllText(Path.Combine(dir, name + ".strm"), "archiverr://movies/" + name + "\n");
        File.WriteAllText(Path.Combine(dir, ".archiverr.json"), JsonSerializer.Serialize(new { item = "movies/" + name, hash = "abc" }));
    }

    private void WriteStubSeries(string name)
    {
        var dir = Path.Combine(StubSeries, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tvshow.nfo"), $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><tvshow><title>{name}</title><uniqueid type=\"tvdb\" default=\"true\">{Math.Abs(name.GetHashCode(StringComparison.Ordinal) % 100000)}</uniqueid></tvshow>");
        File.WriteAllBytes(Path.Combine(dir, "poster.png"), Convert.FromBase64String(Png));
        File.WriteAllText(Path.Combine(dir, ".archiverr.json"), JsonSerializer.Serialize(new { item = "series/" + name, hash = "def" }));
    }
}

/// <summary>A metadata provider that names every episode after its number, standing in for TheTVDB.</summary>
public sealed class FakeEpisodeProvider : IRemoteMetadataProvider<Episode, EpisodeInfo>
{
    public const string ProviderName = "FakeEpisodes";

    public string Name => ProviderName;

    public Task<MetadataResult<Episode>> GetMetadata(EpisodeInfo info, CancellationToken cancellationToken)
        => Task.FromResult(new MetadataResult<Episode>
        {
            HasMetadata = true,
            Item = new Episode { Name = "Provider title " + info.IndexNumber, IndexNumber = info.IndexNumber, ParentIndexNumber = info.ParentIndexNumber },
        });

    public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(EpisodeInfo searchInfo, CancellationToken cancellationToken)
        => Task.FromResult<IEnumerable<RemoteSearchResult>>([]);

    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>The provider's title replaces the one from the file name, for new episodes and for those an earlier run left behind.</summary>
[Collection("Archive")]
public sealed class ArchiverrEpisodeNameRepairTests : ArchiveTestBase, IClassFixture<ArchiverrMigrationFactory>
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private readonly ArchiverrMigrationFactory _m;

    public ArchiverrEpisodeNameRepairTests(ArchiverrMigrationFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
        _m = factory;
    }

    private ArchiverrMigrationService Migration => _f.Services.GetRequiredService<ArchiverrMigrationService>();

    [Fact]
    public async Task ProviderTitleWins_ForNewEpisodes_AndForNamesOfEarlierRuns_WithoutReadingLts()
    {
        await ClientAsync();
        AddFakeProvider();
        var series = await AddLibraryAsync(
            "series",
            CollectionTypeOptions.tvshows,
            o => o.TypeOptions.Single(x => x.Type == "Episode").MetadataFetchers = [FakeEpisodeProvider.ProviderName],
            "Series",
            "Season",
            "Episode");
        Fake(Path.Combine(series, "Live Show", "Season 1", "Live Show S01E01.mkv"), 999);
        await ScanAsync();

        var names = new[]
        {
            "Silo.S02E01.MULTi.1080p.WEB.H264-FW.mkv",
            "Silo.S02E02.The.Pilot.1080p.WEB.mkv",
            "Silo.S02E03.mkv",
            "Silo.S02E04.MULTi.1080p.mkv",
        };
        foreach (var n in names)
        {
            Fake(Path.Combine(_f.Lts, "series", "Silo", "Season 2", n), 3000 + n.Length);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_m.DbPath)!);
        using (var conn = new SqliteConnection($"Data Source={_m.DbPath}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE archived_items (item TEXT PRIMARY KEY, archived_at TEXT NOT NULL);
                CREATE TABLE archive_index (item TEXT PRIMARY KEY, parent TEXT, archived_at TEXT NOT NULL, bytes INTEGER);
                CREATE TABLE item_meta (item TEXT PRIMARY KEY, json TEXT NOT NULL, poster TEXT, source TEXT NOT NULL, updated_at INTEGER NOT NULL);
                INSERT INTO archive_index VALUES ('series/Silo', NULL, '2026-01-02T00:00:00Z', NULL);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        var options = new ArchiverrMigrationOptions { DatabasePath = _m.DbPath, StubRoots = [], RefreshMetadata = true, ProbeMedia = false };

        // ------------------------------------------------------------------ new episodes: the provider replaces the name taken from the file
        _f.Log.Reset();
        ProbeStubEncoder.Reset();
        var first = await Migration.RunAsync(options, false, CancellationToken.None);
        _out.WriteLine(JsonSerializer.Serialize(first, IndentedJson));
        Assert.Equal(TitleStatus.Migrated, first.Titles.Single().Status);
        Assert.Empty(_f.Log.LtsHits); // ReplaceAllMetadata does not make the refresh look at LTS
        Assert.Equal(0, _f.Log.Probes);
        var episodes = Episodes();
        Assert.Equal(4, episodes.Count);
        Assert.Equal(["Provider title 1", "Provider title 2", "Provider title 3", "Provider title 4"], episodes.Select(e => e.Name).ToArray());
        Assert.Equal(0, first.EpisodeNamesRepaired);

        // ------------------------------------------------------------------ what an earlier run left: names from the file name
        var e1 = episodes[0];
        var e2 = episodes[1];
        var e3 = episodes[2];
        var e4 = episodes[3];
        await Rename(e1, ArchiverrNaming.LegacyEpisodeTitle(names[0], 1)); // "MULTi 1080p WEB H264-FW"
        await Rename(e2, ArchiverrNaming.LegacyEpisodeTitle(names[1], 2)); // "The Pilot 1080p WEB"
        await Rename(e3, "Episode 3");
        await Rename(e4, "Edited by hand"); // a name somebody chose is never touched
        Assert.Equal("MULTi 1080p WEB H264-FW", Episodes()[0].Name);

        var ltsFiles = Directory.EnumerateFiles(_f.Lts, "*", SearchOption.AllDirectories).ToArray();
        using (var atime = new AtimeWatch(ltsFiles, _f.Lts))
        {
            // a dry run counts and changes nothing
            var dry = await Migration.RunAsync(options, true, CancellationToken.None);
            Assert.Equal(2, dry.EpisodeNamesRepaired);
            Assert.Contains(dry.Titles.Single().Warnings, w => w.StartsWith("episode names: 2", StringComparison.Ordinal));
            Assert.Equal(["MULTi 1080p WEB H264-FW", "The Pilot 1080p WEB", "Episode 3", "Edited by hand"], Episodes().Select(e => e.Name).ToArray());

            // the real run renames and lets the provider replace
            _f.Log.Reset();
            var repair = await Migration.RunAsync(options, false, CancellationToken.None);
            _out.WriteLine(JsonSerializer.Serialize(repair, IndentedJson));
            Assert.Equal(TitleStatus.AlreadyMigrated, repair.Titles.Single().Status);
            Assert.Equal(2, repair.EpisodeNamesRepaired);
            Assert.Contains(repair.Titles.Single().Warnings, w => w.StartsWith("episode names: 2", StringComparison.Ordinal));
            Assert.Empty(_f.Log.LtsHits);
            Assert.Equal(0, _f.Log.Probes);
            atime.AssertUntouched();
        }

        Assert.Equal(["Provider title 1", "Provider title 2", "Episode 3", "Edited by hand"], Episodes().Select(e => e.Name).ToArray());

        // a second pass has nothing left to repair
        var settled = await Migration.RunAsync(options, false, CancellationToken.None);
        Assert.Equal(0, settled.EpisodeNamesRepaired);

        // without a refresh the repaired name is the cleaned file-name title
        await Rename(Episodes()[0], ArchiverrNaming.LegacyEpisodeTitle(names[0], 1));
        var offline = await Migration.RunAsync(new ArchiverrMigrationOptions { DatabasePath = _m.DbPath, StubRoots = [], RefreshMetadata = false, ProbeMedia = false }, false, CancellationToken.None);
        Assert.Equal(1, offline.EpisodeNamesRepaired);
        Assert.Equal("Episode 1", Episodes()[0].Name);
    }

    private static async Task Rename(Episode episode, string name)
    {
        episode.Name = name;
        await episode.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
    }

    private List<Episode> Episodes()
        => Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode], Recursive = true, DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(true) })
            .OfType<Episode>()
            .Where(e => e.Path.Contains("Silo", StringComparison.Ordinal))
            .OrderBy(e => e.IndexNumber)
            .ToList();

    /// <summary>The provider manager takes its parts in one call that replaces them; this adds one provider to what it has.</summary>
    private void AddFakeProvider()
    {
        var manager = _f.Services.GetRequiredService<IProviderManager>();
        T Get<T>(string field) => (T)manager.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        manager.AddParts(
            Get<IImageProvider[]>("_imageProviders"),
            Get<IMetadataService[]>("_metadataServices"),
            [.. Get<IMetadataProvider[]>("_metadataProviders"), new FakeEpisodeProvider()],
            Get<IMetadataSaver[]>("_savers"),
            Get<IExternalId[]>("_externalIds"),
            Get<IExternalUrlProvider[]>("_externalUrlProviders"));
    }
}
