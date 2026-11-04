using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Archive;
using Jellyboost.Archive.Migration;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using Jellyfin.Server.Integration.Tests;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>
/// Stands in for ffprobe: answers <c>GetMediaInfo</c> with two streams and a runtime, but first applies the same gate as the real
/// <c>MediaEncoder</c> (<see cref="ArchiveGate.ThrowIfArchived"/>), so a probe of LTS outside an allowance fails like in production.
/// </summary>
public class ProbeStubEncoder : System.Reflection.DispatchProxy
{
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> Seen = new();
    private MediaBrowser.Controller.MediaEncoding.IMediaEncoder _inner = null!;

    /// <summary>Gets the paths probed since the last <see cref="Reset"/>.</summary>
    public static IReadOnlyList<string> Probed => Seen.ToArray();

    /// <summary>Gets the runtime every probed file reports.</summary>
    public static long RunTimeTicks => TimeSpan.FromMinutes(42).Ticks;

    public static MediaBrowser.Controller.MediaEncoding.IMediaEncoder Wrap(MediaBrowser.Controller.MediaEncoding.IMediaEncoder inner)
    {
        var proxy = Create<MediaBrowser.Controller.MediaEncoding.IMediaEncoder, ProbeStubEncoder>();
        ((ProbeStubEncoder)(object)proxy)._inner = inner;
        return proxy;
    }

    public static void Reset() => Seen.Clear();

    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == "GetMediaInfo" && args![0] is MediaBrowser.Controller.MediaEncoding.MediaInfoRequest request)
        {
            ArchiveGate.ThrowIfArchived(request.MediaSource.Path);
            Seen.Enqueue(request.MediaSource.Path);
            return Task.FromResult(new MediaBrowser.Model.MediaInfo.MediaInfo
            {
                Container = "mkv",
                RunTimeTicks = RunTimeTicks,
                MediaStreams =
                [
                    new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080, RealFrameRate = 24, IsDefault = true },
                    new MediaStream { Index = 1, Type = MediaStreamType.Audio, Codec = "aac", Channels = 2, Language = "eng", IsDefault = true },
                ],
                MediaAttachments = [],
                Chapters = [],
            });
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}

/// <summary>The archive test server with the path of an Archiverr database configured.</summary>
public sealed class ArchiverrMigrationFactory : ArchiveFactory
{
    /// <summary>Gets the path of the Archiverr database of this server.</summary>
    public string DbPath => Path.Combine(Root, "archiverr", "archiverr.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            var registered = services.Last(d => d.ServiceType == typeof(MediaBrowser.Controller.MediaEncoding.IMediaEncoder));
            services.AddSingleton(sp => ProbeStubEncoder.Wrap((MediaBrowser.Controller.MediaEncoding.IMediaEncoder)registered.ImplementationFactory!(sp)));
            Options.ArchiverrDatabasePath = DbPath;
        });
    }
}

/// <summary>
/// The migration from Archiverr on a temp NAS: live libraries, Archiverr's stub libraries (in the same virtual folders, as the
/// Archiverr plugin did), an archive disk laid out like Archiverr's, and a database made of rows of the production one.
/// </summary>
[Collection("Archive")]
public sealed class ArchiverrMigrationTests : ArchiveTestBase, IClassFixture<ArchiverrMigrationFactory>
{
    private const string Harry = "Harry Potter and the Philosopher's Stone (2001)";
    private const string Lilo = "Lilo & Stitch (2025)";
    private const string Shrek = "Shrek (2001)";
    private const string Mm = "0.5 mm (2014)";
    private const string Dictator = "The Dictator (2012)";
    private const string Y1917 = "1917 (2019)";

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private readonly ArchiverrMigrationFactory _m;

    public ArchiverrMigrationTests(ArchiverrMigrationFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
        _m = factory;
    }

    private string LiveMovies => Path.Combine(_f.Sts, "movies");

    private string LiveSeries => Path.Combine(_f.Sts, "series");

    private string StubMovies => Path.Combine(_f.Sts, "archived", "movies");

    private string StubSeries => Path.Combine(_f.Sts, "archived", "series");

    private ArchiverrMigrationService Migration => _f.Services.GetRequiredService<ArchiverrMigrationService>();

    private ArchiverrMigrationOptions Options => new() { DatabasePath = _m.DbPath, StubRoots = [StubMovies, StubSeries], RefreshMetadata = false };

    private string Lts(params string[] parts) => Path.Combine([_f.Lts, .. parts]);

    [Fact]
    public async Task MigratesTheArchive_DryRunTouchesNothing_FailuresKeepStubs_SecondRunFinishesAndIsIdempotent()
    {
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var world = await BuildWorldAsync(client, userId);
        var ltsFiles = Directory.EnumerateFiles(_f.Lts, "*", SearchOption.AllDirectories).ToArray();

        // ------------------------------------------------------------------ dry run, through the endpoint
        var itemsBefore = CountItems();
        var rowsBefore = Inventory.All().Count;
        ArchiverrMigrationReport dry;
        using (var atime = new AtimeWatch(ltsFiles, _f.Lts))
        {
            _f.Log.Reset();
            using var response = await client.PostAsync("Jellyboost/Archive/Migration/Archiverr?dryRun=true", null);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            dry = JsonSerializer.Deserialize<ArchiverrMigrationReport>(body, WebJson)!;
            Assert.Empty(_f.Log.LtsHits);
            atime.AssertUntouched();
        }

        Assert.True(dry.DryRun);
        Assert.True(dry.Ran);
        Assert.False(dry.Lts.Performed);
        Assert.Equal(10, dry.Lts.TitlesToList); // title directories the real run reads
        Assert.Equal(itemsBefore, CountItems());
        Assert.Equal(rowsBefore, Inventory.All().Count);
        Assert.False(Migration.HasMarker());
        Assert.False(File.Exists(Path.Combine(LiveMovies, Harry, ".jellyboost")));
        Assert.Equal(11, dry.Titles.Count);
        Assert.All(dry.Titles, t => Assert.Equal(TitleStatus.WouldMigrate, t.Status));
        Assert.Equal("existing item " + world.LiloPath, dry.Titles.Single(t => t.Key == "movies/" + Lilo).Match);
        Assert.Contains("existing item", dry.Titles.Single(t => t.Key == "movies/" + Shrek).Match, StringComparison.Ordinal);
        Assert.Equal(2, dry.StubLibraries.Count);
        Assert.All(dry.StubLibraries, s => Assert.False(s.Removed));
        Assert.Equal(1, dry.StubLibraries.Single(s => s.Category == "movies").StubItems);
        Output(dry);

        // ------------------------------------------------------------------ the startup step does the real run
        ProbeStubEncoder.Reset();
        var report = (await Migration.RunIfNeededAsync(Options, CancellationToken.None))!;
        Output(report);
        Assert.False(report.DryRun);
        Assert.True(report.Lts.Performed);
        Assert.True(Migration.HasMarker());
        Assert.Null(await Migration.RunIfNeededAsync(Options, CancellationToken.None)); // the marker: it never runs twice at startup

        // each of the 15 media files once, plus its 4 external subtitles (Jellyfin probes those too)
        Assert.Equal(15, ProbeStubEncoder.Probed.Count(p => p.EndsWith(".mkv", StringComparison.Ordinal)));
        Assert.Equal(4, ProbeStubEncoder.Probed.Count(p => p.EndsWith(".srt", StringComparison.Ordinal)));
        Assert.Equal(19, ProbeStubEncoder.Probed.Count);
        Assert.All(ProbeStubEncoder.Probed, p => Assert.StartsWith(_f.Lts, p, StringComparison.Ordinal));
        Assert.DoesNotContain(report.Titles.SelectMany(t => t.Warnings), w => w.StartsWith("probe of", StringComparison.Ordinal));
        Assert.Null(ArchiveGate.CurrentAllowance); // the allowance did not leak
        Assert.Throws<InvalidOperationException>(() => ArchiveGate.ThrowIfArchived(Lts("movies", Harry, Harry + ".mkv"))); // and the gate is closed again
        Assert.Equal(9, report.Migrated);
        Assert.Equal(2, report.Failed);
        Assert.Equal(0, report.Skipped);
        Assert.Equal(15, report.Files);
        Assert.Contains("missing on LTS", report.Titles.Single(t => t.Key == "movies/" + Y1917).Reason, StringComparison.Ordinal);
        Assert.Contains("missing on LTS", report.Titles.Single(t => t.Key == "series/The Bureau").Reason, StringComparison.Ordinal);
        Assert.All(report.StubLibraries, s => Assert.False(s.Removed)); // a failed title keeps its library's stubs
        Assert.Contains(report.FollowUps, f => f.StartsWith("movies/" + Y1917 + " failed", StringComparison.Ordinal));

        // movie (a): the original item was still in the library
        var lilo = Inventory.GetByItem(world.LiloId)!;
        Assert.Equal(StorageTier.Lts, lilo.Tier);
        Assert.Equal(Lts("movies", Lilo, Lilo + ".mkv"), lilo.LtsPath);
        Assert.Equal(world.LiloPath, lilo.StsPath);
        Assert.Equal(lilo.LtsPath, Library.GetItemById(world.LiloId)!.Path);
        Assert.Single(Inventory.GetSidecars(lilo));
        Assert.Equal(Path.Combine(LiveMovies, Lilo, Lilo + ".en.srt"), Inventory.GetSidecars(lilo)[0].Sts);
        Assert.True((await SnapshotAsync(client, userId, world.LiloId)).Played); // its own user data never moved

        // movie (b): matched by provider id to a stale item with another name
        var shrek = Inventory.GetByItem(world.ShrekId)!;
        Assert.Equal(world.ShrekPath, shrek.StsPath);
        Assert.Equal(Lts("movies", Shrek, Shrek + ".mkv"), shrek.LtsPath);
        Assert.Equal(shrek.LtsPath, Library.GetItemById(world.ShrekId)!.Path);

        // movie (c): only the stub existed: the movie is created at its STS path, from the stub's metadata, images and user data
        var harryId = Library.GetNewItemId(Path.Combine(LiveMovies, Harry, Harry + ".mkv"), typeof(Movie));
        var harry = Assert.IsType<Movie>(Library.GetItemById(harryId));
        await Task.Delay(1500); // a favorite copied from the stub must not start a restore job (the favorite policy ignores imports)
        harry = Assert.IsType<Movie>(Library.GetItemById(harryId));
        Assert.Equal(0, (await _f.Services.GetRequiredService<ArchiveJobStore>().ListAsync(null, 0, 50)).Total);
        Assert.Equal(Lts("movies", Harry, Harry + ".mkv"), harry.Path);
        Assert.Equal("Harry Potter and the Philosopher's Stone", harry.Name);
        Assert.Equal("671", harry.ProviderIds["Tmdb"]);
        Assert.Equal("tt0241527", harry.ProviderIds["Imdb"]);
        Assert.Equal(2001, harry.ProductionYear);
        Assert.Equal(world.LiveMoviesFolderId, harry.ParentId);
        Assert.Equal(world.ParentOfScannedMovie, harry.ParentId); // the same parent the scanner gives
        var harryImage = Assert.Single(harry.ImageInfos);
        Assert.StartsWith(harry.GetInternalMetadataPath(), harryImage.Path, StringComparison.Ordinal);
        Assert.True(File.Exists(harryImage.Path));
        Assert.Equal(ProbeStubEncoder.RunTimeTicks, harry.RunTimeTicks); // probed once: runtime and streams are stored
        Assert.Equal(2, _f.Services.GetRequiredService<MediaBrowser.Controller.Persistence.IMediaStreamRepository>().GetMediaStreams(new MediaBrowser.Controller.Persistence.MediaStreamQuery { ItemId = harryId }).Count);
        Assert.True(File.Exists(Path.Combine(LiveMovies, Harry, ".jellyboost")));
        Assert.DoesNotContain(Directory.EnumerateFiles(Path.Combine(LiveMovies, Harry)), f => !f.EndsWith(".jellyboost", StringComparison.Ordinal));
        var harryRow = Inventory.GetByItem(harryId)!;
        Assert.Equal(StorageTier.Lts, harryRow.Tier);
        Assert.Equal(Path.Combine(LiveMovies, Harry, Harry + ".mkv"), harryRow.StsPath);
        Assert.Equal(4000, harryRow.Bytes);
        Assert.Equal(Path.Combine(LiveMovies, Harry, Harry + ".en.srt"), Assert.Single(Inventory.GetSidecars(harryRow)).Sts);
        var harryDto = await SnapshotAsync(client, userId, harryId);
        Assert.True(harryDto.Played);
        Assert.True(harryDto.Favorite);
        Assert.Contains(report.Titles.Single(t => t.Key == "movies/" + Harry).Warnings, w => w.StartsWith("1 other file(s) stay on LTS", StringComparison.Ordinal));

        // movie (d): no stub folder and a legacy nested archive directory
        var mmId = Library.GetNewItemId(Path.Combine(LiveMovies, Mm, Mm + ".mkv"), typeof(Movie));
        var mmRow = Inventory.GetByItem(mmId)!;
        Assert.Equal(Lts("movies", Mm, Mm, Mm + ".mkv"), mmRow.LtsPath); // the file is where Archiverr's nesting left it
        Assert.Equal(Path.Combine(LiveMovies, Mm, Mm + ".mkv"), mmRow.StsPath); // and its STS path is not nested
        Assert.Equal("0.5 mm", Library.GetItemById(mmId)!.Name);
        Assert.Contains(report.Titles.Single(t => t.Key == "movies/" + Mm).Warnings, w => w.Contains("no stub folder", StringComparison.Ordinal));

        // movie (e): a loose file at the root of the category
        var dictId = Library.GetNewItemId(Path.Combine(LiveMovies, Dictator + ".mkv"), typeof(Movie));
        var dictRow = Inventory.GetByItem(dictId)!;
        Assert.Equal(Lts("movies", Dictator + ".mkv"), dictRow.LtsPath);
        Assert.Equal(Path.Combine(LiveMovies, Dictator + ".mkv"), dictRow.StsPath);
        Assert.Equal(Path.Combine(LiveMovies, Dictator + ".en.srt"), Assert.Single(Inventory.GetSidecars(dictRow)).Sts);

        // series (a): partly archived; the series and its live season stay as they are
        var paw = Assert.IsType<Series>(Library.GetItemById(world.PawId));
        var pawSeasons = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Season], ParentId = paw.Id, DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(true) }).OfType<Season>().OrderBy(s => s.IndexNumber).ToList();
        Assert.Equal([1, 2, 3], pawSeasons.Select(s => s.IndexNumber ?? -1).ToArray());
        var pawEps = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode], AncestorIds = [paw.Id], DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(true) }).OfType<Episode>().ToList();
        Assert.Equal(5, pawEps.Count); // S1 x2, S2 x2 (one is a double episode), S3 x1 (live)
        var s1e1 = pawEps.Single(e => e.ParentIndexNumber == 1 && e.IndexNumber == 1);
        Assert.Equal(Lts("series", "Paw Patrol", "Season 1", "Paw Patrol S01E01.mkv"), s1e1.Path);
        Assert.Equal(Path.Combine(LiveSeries, "Paw Patrol", "Season 1", "Paw Patrol S01E01.mkv"), Inventory.GetByItem(s1e1.Id)!.StsPath);
        Assert.Equal(pawSeasons[0].Id, s1e1.SeasonId);
        Assert.Equal(paw.Id, s1e1.SeriesId);
        Assert.Equal(2, _f.Services.GetRequiredService<MediaBrowser.Controller.Persistence.IMediaStreamRepository>().GetMediaStreams(new MediaBrowser.Controller.Persistence.MediaStreamQuery { ItemId = s1e1.Id }).Count);
        Assert.True((await SnapshotAsync(client, userId, s1e1.Id)).Played); // the watched state came back by provider id
        var double2 = pawEps.Single(e => e.ParentIndexNumber == 2 && e.IndexNumber == 2);
        Assert.Equal(3, double2.IndexNumberEnd);
        var doubleRow = Inventory.GetByItem(double2.Id)!;
        Assert.Equal([double2.Id], JsonSerializer.Deserialize<Guid[]>(doubleRow.ItemIds)!);
        var s2e1 = pawEps.Single(e => e.ParentIndexNumber == 2 && e.IndexNumber == 1);
        Assert.Single(Inventory.GetSidecars(Inventory.GetByItem(s2e1.Id)!));
        Assert.Null(Inventory.GetByItem(pawEps.Single(e => e.ParentIndexNumber == 3).Id)); // the live season has no row
        Assert.True(Inventory.HasArchivedFiles(paw.Id));
        Assert.True(Inventory.HasArchivedFiles(pawSeasons[0].Id));
        Assert.False(Inventory.HasArchivedFiles(pawSeasons[2].Id));
        Assert.True(File.Exists(Path.Combine(LiveSeries, "Paw Patrol", "Season 1", ".jellyboost")));

        // series (b): fully archived, the series folder did not exist; created from the stub, specials included
        var squidFolder = Path.Combine(LiveSeries, "Squid Game");
        var squid = Assert.IsType<Series>(Library.FindByPath(squidFolder, true));
        Assert.Equal("2023001", squid.ProviderIds["Tvdb"]);
        Assert.True(File.Exists(Path.Combine(squidFolder, "tvshow.nfo")));
        Assert.NotEmpty(squid.ImageInfos);
        Assert.True((await SnapshotAsync(client, userId, squid.Id)).Favorite);
        var squidSeasons = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Season], ParentId = squid.Id, DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(true) }).OfType<Season>().OrderBy(s => s.IndexNumber).ToList();
        Assert.Equal([0, 1], squidSeasons.Select(s => s.IndexNumber ?? -1).ToArray());
        var squidEps = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode], AncestorIds = [squid.Id], DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(true) }).OfType<Episode>().OrderBy(e => e.ParentIndexNumber).ThenBy(e => e.IndexNumber).ToList();
        Assert.Equal(4, squidEps.Count);
        Assert.Equal("Making Of", squidEps[0].Name);
        Assert.Equal(0, squidEps[0].ParentIndexNumber);
        Assert.Equal("Red Light, Green Light", squidEps[1].Name);
        Assert.All(squidEps, e => Assert.Equal(StorageTier.Lts, Inventory.GetByItem(e.Id)!.Tier));
        Assert.True(File.Exists(Path.Combine(squidFolder, "Specials", ".jellyboost")));
        Assert.True(Inventory.HasArchivedFiles(squid.Id));

        // series (c): a legacy nested show directory
        var bridge = Assert.IsType<Series>(Library.FindByPath(Path.Combine(LiveSeries, "Bridgerton"), true));
        var bridgeEps = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode], AncestorIds = [bridge.Id], DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(true) }).OfType<Episode>().ToList();
        Assert.Equal(2, bridgeEps.Count);
        Assert.All(bridgeEps, e => Assert.StartsWith(Lts("series", "Bridgerton", "Bridgerton", "Season 01"), Inventory.GetByItem(e.Id)!.LtsPath, StringComparison.Ordinal));
        Assert.All(bridgeEps, e => Assert.StartsWith(Path.Combine(LiveSeries, "Bridgerton", "Season 01"), Inventory.GetByItem(e.Id)!.StsPath, StringComparison.Ordinal));

        // every row is LTS, nothing but the failed titles is missing
        Assert.Equal(15, Inventory.All().Count);
        Assert.All(Inventory.All(), r => Assert.Equal(StorageTier.Lts, r.Tier));

        // ------------------------------------------------------------------ a full scan keeps everything and never reads LTS
        var itemsAfter = CountItems();
        var allLts = Directory.EnumerateFiles(_f.Lts, "*", SearchOption.AllDirectories).ToArray();
        using (var atime = new AtimeWatch(allLts, _f.Lts))
        {
            _f.Log.Reset();
            await ScanAsync();
            Assert.True(_f.Log.LtsHits.Count == 0, "LTS hits during the scan:\n" + string.Join("\n", _f.Log.LtsHits.Distinct()));
            Assert.Equal(0, _f.Log.Probes);
            atime.AssertUntouched();
        }

        Assert.Equal(itemsAfter, CountItems());
        Assert.NotNull(Library.GetItemById(harryId));
        Assert.NotNull(Library.GetItemById(s1e1.Id));
        Assert.NotNull(Library.GetItemById(squidEps[0].Id));
        Assert.Equal(15, Inventory.All().Count);

        // ------------------------------------------------------------------ a migrated movie streams the bytes from LTS
        var harryBytes = await File.ReadAllBytesAsync(harry.Path);
        using (var info = JsonDocument.Parse(await GetAsync(client, $"Items/{harryId}/PlaybackInfo?userId={userId}")))
        {
            var source = info.RootElement.GetProperty("MediaSources")[0];
            Assert.Equal(harry.Path, source.GetProperty("Path").GetString());
            using var full = await client.GetAsync($"Videos/{harryId}/stream?static=true&mediaSourceId={source.GetProperty("Id").GetString()}");
            Assert.Equal(HttpStatusCode.OK, full.StatusCode);
            Assert.Equal(harryBytes, await full.Content.ReadAsByteArrayAsync());
        }

        // ------------------------------------------------------------------ second run: the failed titles now have their files
        Fake(Lts("movies", Y1917, Y1917 + ".mkv"), 6000);
        Fake(Lts("series", "The Bureau", "Season 1", "The Bureau S01E01.mkv"), 1100);
        Fake(Lts("series", "The Bureau", "Season 1", "The Bureau S01E02.mkv"), 1200);
        var second = await Migration.RunAsync(Options, false, CancellationToken.None);
        Output(second);
        Assert.Equal(2, second.Migrated);
        Assert.Equal(9, second.AlreadyMigrated);
        Assert.Equal(0, second.Failed);
        Assert.True(second.Lts.Directories <= 6, "only the two missing titles are listed, directories read: " + second.Lts.Directories);
        Assert.Equal(18, Inventory.All().Count);
        Assert.All(second.StubLibraries, s => Assert.True(s.Removed, s.Root + ": " + s.Reason));

        // the stub libraries are gone: library paths, items, folders
        var locations = Library.GetVirtualFolders().SelectMany(f => f.Locations ?? []).ToArray();
        Assert.DoesNotContain(StubMovies, locations);
        Assert.DoesNotContain(StubSeries, locations);
        Assert.Contains(LiveMovies, locations);
        Assert.Null(Library.FindByPath(Path.Combine(StubMovies, Harry, Harry + ".strm"), false));
        Assert.Null(Library.FindByPath(Path.Combine(StubSeries, "Squid Game"), true));
        Assert.False(Directory.Exists(Path.Combine(StubMovies, Harry)));
        Assert.False(Directory.Exists(Path.Combine(StubSeries, "Squid Game")));
        Assert.True(Directory.Exists(Path.Combine(StubMovies, "Not A Stub"))); // foreign folders are never touched
        Assert.Contains(second.FollowUps, f => f.Contains("Not A Stub", StringComparison.Ordinal) || f.Contains("not Archiverr stubs", StringComparison.Ordinal));

        // the user data of the stub survived the removal of the stub
        Assert.True((await SnapshotAsync(client, userId, harryId)).Played);
        Assert.True((await SnapshotAsync(client, userId, squid.Id)).Favorite);

        // a full scan again: nothing lost, LTS untouched
        var count = CountItems();
        _f.Log.Reset();
        await ScanAsync();
        Assert.Empty(_f.Log.LtsHits);
        Assert.Equal(count, CountItems());
        Assert.NotNull(Library.GetItemById(Library.GetNewItemId(Path.Combine(LiveMovies, Y1917, Y1917 + ".mkv"), typeof(Movie))));

        // ------------------------------------------------------------------ third run: idempotent, and the disk is not read
        var rows = Inventory.All().Select(r => (r.FileId, r.LtsPath, r.StsPath)).OrderBy(r => r.FileId).ToArray();
        _f.Log.Reset();
        var third = await Migration.RunAsync(Options, false, CancellationToken.None);
        Assert.Equal(11, third.AlreadyMigrated);
        Assert.Equal(0, third.Migrated);
        Assert.False(third.Lts.Performed);
        Assert.Equal(rows, Inventory.All().Select(r => (r.FileId, r.LtsPath, r.StsPath)).OrderBy(r => r.FileId).ToArray());
        Assert.Equal(count, CountItems());
    }

    [Fact]
    public async Task Status_WaitFalseStartsInTheBackground_AndTheStatusHoldsTheReport()
    {
        var client = await ClientAsync();
        using (var idle = JsonDocument.Parse(await GetAsync(client, "Jellyboost/Archive/Migration/Archiverr/Status")))
        {
            Assert.False(idle.RootElement.GetProperty("Running").GetBoolean());
        }

        using (var started = await client.PostAsync("Jellyboost/Archive/Migration/Archiverr?dryRun=true&wait=false", null))
        {
            Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
            Assert.True(JsonDocument.Parse(await started.Content.ReadAsStringAsync()).RootElement.TryGetProperty("Running", out _));
        }

        JsonElement status = default;
        for (var i = 0; i < 100; i++)
        {
            status = JsonDocument.Parse(await GetAsync(client, "Jellyboost/Archive/Migration/Archiverr/Status")).RootElement;
            if (!status.GetProperty("Running").GetBoolean() && status.TryGetProperty("LastReport", out _))
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.False(status.GetProperty("Running").GetBoolean());
        Assert.False(status.TryGetProperty("LastError", out _)); // null properties are left out
        var polled = JsonSerializer.Deserialize<ArchiverrMigrationReport>(status.GetProperty("LastReport").GetRawText(), WebJson)!;

        var waited = JsonSerializer.Deserialize<ArchiverrMigrationReport>(await PostBodyAsync(client, "Jellyboost/Archive/Migration/Archiverr?dryRun=true"), WebJson)!;
        Assert.True(polled.DryRun);
        Assert.Equal(waited.Ran, polled.Ran);
        Assert.Equal(waited.NotRunReason, polled.NotRunReason);
        Assert.Equal(waited.Titles.Select(t => t.Key + t.Status), polled.Titles.Select(t => t.Key + t.Status));
    }

    [Fact]
    public async Task Status_RequiresElevation()
    {
        var admin = await ClientAsync();
        var name = "plain" + Guid.NewGuid().ToString("N")[..6];
        using (var create = await admin.PostAsJsonAsync("Users/New", new { Name = name, Password = "pw-" + name }))
        {
            Assert.True(create.IsSuccessStatusCode, await create.Content.ReadAsStringAsync());
        }

        using var login = new HttpRequestMessage(HttpMethod.Post, "Users/AuthenticateByName");
        login.Headers.TryAddWithoutValidation(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader);
        login.Content = JsonContent.Create(new { Username = name, Pw = "pw-" + name });
        using var loginResponse = await _f.CreateClient().SendAsync(login);
        var token = (await loginResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("AccessToken").GetString();
        var user = _f.CreateClient();
        user.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader + $", Token=\"{token}\"");

        using var status = await user.GetAsync("Jellyboost/Archive/Migration/Archiverr/Status");
        Assert.Equal(HttpStatusCode.Forbidden, status.StatusCode);
        using var start = await user.PostAsync("Jellyboost/Archive/Migration/Archiverr?dryRun=true&wait=false", null);
        Assert.Equal(HttpStatusCode.Forbidden, start.StatusCode);
    }

    private static async Task<string> PostBodyAsync(HttpClient client, string url)
    {
        using var response = await client.PostAsync(url, null);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return body;
    }

    private void Output(ArchiverrMigrationReport r)
        => _out.WriteLine(JsonSerializer.Serialize(r, IndentedJson));

    private int CountItems()
        => Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode], Recursive = true, DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(false) }).Count;

    // ---------------------------------------------------------------- the world

    private async Task<World> BuildWorldAsync(HttpClient client, Guid userId)
    {
        await AddLibraryAsync("movies", CollectionTypeOptions.movies, "Movie");
        await AddLibraryAsync("series", CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
        Directory.CreateDirectory(StubMovies);
        Directory.CreateDirectory(StubSeries);
        Library.AddMediaPath("movies", new MediaBrowser.Model.Configuration.MediaPathInfo(StubMovies));
        Library.AddMediaPath("series", new MediaBrowser.Model.Configuration.MediaPathInfo(StubSeries));

        // --- the live libraries: Lilo's item survives in the library (its file moved to LTS), Paw Patrol's season 3 is on STS
        var liloFile = Fake(Path.Combine(LiveMovies, Lilo, Lilo + ".mkv"), 2000);
        Fake(Path.Combine(LiveMovies, "Control (2000)", "Control (2000).mkv"), 1500); // an unrelated live movie: the parent the scanner gives
        Fake(Path.Combine(LiveSeries, "Paw Patrol", "Season 3", "Paw Patrol S03E01.mkv"), 1300);
        Fake(Path.Combine(LiveSeries, "Paw Patrol", "Season 1", "Paw Patrol S01E01.mkv"), 1001); // played, then archived the Archiverr way (gone)
        await ScanAsync();
        var lilo = Library.FindByPath(liloFile, false)!;
        var control = Library.FindByPath(Path.Combine(LiveMovies, "Control (2000)", "Control (2000).mkv"), false)!;
        var paw = (Series)Library.FindByPath(Path.Combine(LiveSeries, "Paw Patrol"), true)!;
        paw.ProviderIds["Tvdb"] = "272472";
        await paw.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        var oldEpisode = Library.FindByPath(Path.Combine(LiveSeries, "Paw Patrol", "Season 1", "Paw Patrol S01E01.mkv"), false)!;
        await PostAsync(client, $"UserPlayedItems/{oldEpisode.Id}?userId={userId}");
        await PostAsync(client, $"UserPlayedItems/{lilo.Id}?userId={userId}");
        Directory.Delete(Path.Combine(LiveSeries, "Paw Patrol", "Season 1"), true); // what Archiverr's move did
        File.Delete(liloFile);
        Directory.Delete(Path.Combine(LiveMovies, Lilo), true);
        await ScanAsync(); // removes the episode (its user data is kept by provider id) ...
        Assert.Null(Library.GetItemById(oldEpisode.Id));
        paw = (Series)Library.GetItemById(paw.Id)!;

        var parent = (Folder)Library.GetItemById(control.ParentId)!;

        // --- Archiverr's stub libraries
        WriteStubMovie(Harry, "671", "tt0241527");
        Directory.CreateDirectory(Path.Combine(StubMovies, "Not A Stub"));
        await File.WriteAllTextAsync(Path.Combine(StubMovies, "Not A Stub", "readme.txt"), "someone else's");
        WriteStubSeries("Squid Game");
        await ScanAsync();
        var stubHarry = Library.FindByPath(Path.Combine(StubMovies, Harry, Harry + ".strm"), false);
        Assert.NotNull(stubHarry);
        var stubSquid = Library.FindByPath(Path.Combine(StubSeries, "Squid Game"), true);
        Assert.NotNull(stubSquid);
        await PostAsync(client, $"UserPlayedItems/{stubHarry!.Id}?userId={userId}");
        await PostAsync(client, $"UserFavoriteItems/{stubHarry.Id}?userId={userId}");
        await PostAsync(client, $"UserFavoriteItems/{stubSquid!.Id}?userId={userId}");

        // the last scan is behind us: these stale items (their files are gone) stay until the migration
        // case (a): Lilo's item is still in the library, as in a library that has not scanned since Archiverr moved the file
        var liloItem = new Movie { Id = lilo.Id, Name = "Lilo & Stitch", Path = liloFile, ParentId = parent.Id, DateCreated = DateTime.UtcNow, DateModified = DateTime.UtcNow };
        Library.CreateItem(liloItem, parent);
        await PostAsync(client, $"UserPlayedItems/{lilo.Id}?userId={userId}");

        // a stale item that only the provider id can match to the Shrek of the archive
        var shrekPath = Path.Combine(LiveMovies, "Shrek.2001.1080p", "Shrek.2001.1080p.mkv");
        var shrekItem = new Movie { Id = Library.GetNewItemId(shrekPath, typeof(Movie)), Name = "Shrek", Path = shrekPath, ParentId = parent.Id, DateCreated = DateTime.UtcNow, DateModified = DateTime.UtcNow };
        shrekItem.ProviderIds["Tmdb"] = "808";
        Library.CreateItem(shrekItem, parent);

        // --- the archive disk, laid out like Archiverr's
        Fake(Lts("movies", Shrek, Shrek + ".mkv"), 3000);
        Fake(Lts("movies", Harry, Harry + ".mkv"), 4000);
        Fake(Lts("movies", Harry, Harry + ".en.srt"), 300);
        Fake(Lts("movies", Harry, "poster.jpg"), 100);
        Fake(Lts("movies", Mm, Mm, Mm + ".mkv"), 2500); // legacy nested: the only entry is a directory of the same name
        Fake(Lts("movies", Dictator + ".mkv"), 3500);
        Fake(Lts("movies", Dictator + ".en.srt"), 200);
        Fake(Lts("movies", Lilo, Lilo + ".mkv"), 2000);
        Fake(Lts("movies", Lilo, Lilo + ".en.srt"), 150);
        Fake(Lts("series", "Paw Patrol", "Season 1", "Paw Patrol S01E01.mkv"), 1001);
        Fake(Lts("series", "Paw Patrol", "Season 1", "Paw Patrol S01E02.mkv"), 1002);
        Fake(Lts("series", "Paw Patrol", "Season 2", "Paw Patrol S02E01.mkv"), 1003);
        Fake(Lts("series", "Paw Patrol", "Season 2", "Paw Patrol S02E01.en.srt"), 90);
        Fake(Lts("series", "Paw Patrol", "Season 2", "Paw Patrol S02E02-E03.mkv"), 1004);
        Fake(Lts("series", "Squid Game", "Season 01", "Squid Game S01E01 Red Light, Green Light.mkv"), 2001);
        Fake(Lts("series", "Squid Game", "Season 01", "Squid Game S01E02 Hell.mkv"), 2002);
        Fake(Lts("series", "Squid Game", "Season 01", "Squid Game S01E03.mkv"), 2003);
        Fake(Lts("series", "Squid Game", "Specials", "Squid Game S00E01 Making Of.mkv"), 2004);
        Fake(Lts("series", "Bridgerton", "Bridgerton", "Season 01", "Bridgerton S01E01.mkv"), 2101);
        Fake(Lts("series", "Bridgerton", "Bridgerton", "Season 01", "Bridgerton S01E02.mkv"), 2102);

        // --- archiverr.db
        Directory.CreateDirectory(Path.GetDirectoryName(_m.DbPath)!);
        using (var conn = new SqliteConnection($"Data Source={_m.DbPath}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = ArchiverrFixtures.SubsetSql;
            await cmd.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        return new World(lilo.Id, liloFile, shrekItem.Id, shrekPath, paw.Id, parent.Id, control.ParentId);
    }

    private void WriteStubMovie(string name, string tmdb, string imdb)
    {
        var dir = Path.Combine(StubMovies, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".nfo"), $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <movie>
              <title>Harry Potter and the Philosopher's Stone</title>
              <year>2001</year>
              <plot>Harry Potter has lived under the stairs.</plot>
              <runtime>152</runtime>
              <mpaa>GB-PG</mpaa>
              <genre>Adventure</genre>
              <genre>Fantasy</genre>
              <uniqueid type="tmdb" default="true">{tmdb}</uniqueid>
              <uniqueid type="imdb">{imdb}</uniqueid>
              <tmdbid>{tmdb}</tmdbid>
              <dateadded>2024-02-09 21:56:31</dateadded>
              <tag>Archived</tag>
              <lockdata>true</lockdata>
            </movie>
            """);
        File.WriteAllText(Path.Combine(dir, name + ".strm"), "archiverr://movies/" + name + "\n");
        File.WriteAllBytes(Path.Combine(dir, "poster.png"), Convert.FromBase64String(Png));
        File.WriteAllText(Path.Combine(dir, ".archiverr.json"), JsonSerializer.Serialize(new { item = "movies/" + name, hash = "abc" }));
    }

    private void WriteStubSeries(string name)
    {
        var dir = Path.Combine(StubSeries, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tvshow.nfo"), """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <tvshow>
              <title>Squid Game</title>
              <plot>Hundreds of cash-strapped players accept a strange invitation.</plot>
              <uniqueid type="tvdb" default="true">2023001</uniqueid>
              <uniqueid type="tmdb">93405</uniqueid>
              <tag>Archived</tag>
            </tvshow>
            """);
        File.WriteAllBytes(Path.Combine(dir, "poster.png"), Convert.FromBase64String(Png));
        File.WriteAllText(Path.Combine(dir, ".archiverr.json"), JsonSerializer.Serialize(new { item = "series/" + name, hash = "def" }));
    }

    private sealed record World(Guid LiloId, string LiloPath, Guid ShrekId, string ShrekPath, Guid PawId, Guid LiveMoviesFolderId, Guid ParentOfScannedMovie);
}
