using System.Xml.Serialization;
using Jellyboost.Abstractions;
using Jellyboost.Archive;
using Jellyboost.Archive.Configuration;
using Jellyboost.Data.Entities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyboost.Integration.Tests;

/// <summary>A server restarted on the same data directory, and a server with archiving off.</summary>
[Collection("Archive")]
public sealed class ArchiveRestartAndOffTests
{
    private readonly ITestOutputHelper _out;

    public ArchiveRestartAndOffTests(ITestOutputHelper output)
    {
        _out = output;
    }

    [Fact]
    public async Task Restart_InventoryReloadsFromTheDb_AndTheScanStillKeepsTheItems()
    {
        var root = Path.Combine(Path.GetTempPath(), "jb-restart-" + Guid.NewGuid().ToString("N")[..8]);
        Guid movieId, episodeId, seasonId, seriesId;
        string movieLts, episodeLts;
        string ltsRoot;

        // ---- first run: archive a movie and an episode, with the LTS root given through DI
        using (var first = new ArchiveFactory(new ArchiveFactoryOptions(Enabled: true, Root: root)))
        {
            ltsRoot = first.Lts;
            var h = new Harness(first, _out);
            var movieLib = await h.AddLib("movies-restart", CollectionTypeOptions.movies, "Movie");
            var tvLib = await h.AddLib("series-restart", CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
            var movieFile = Harness.MakeFake(Path.Combine(movieLib, "Restart Movie (2019)", "Restart Movie (2019).mkv"), 2222);
            var e1 = Harness.MakeFake(Path.Combine(tvLib, "Restart Show", "Season 01", "Restart Show S01E01.mkv"), 2223);
            Harness.MakeFake(Path.Combine(tvLib, "Restart Show", "Season 01", "Restart Show S01E02.mkv"), 2224);
            await h.Scan();

            var movie = (Video)h.Lib.FindByPath(movieFile, false)!;
            var ep = Assert.IsType<Episode>(h.Lib.FindByPath(e1, false));
            await h.Seed(movie);
            await h.Seed(ep);
            movieId = movie.Id;
            episodeId = ep.Id;
            seasonId = ep.SeasonId;
            seriesId = ep.SeriesId;
            movieLts = (await h.Mover.ArchiveFileAsync(new ArchiveFileRequest(movieFile, movieLib, [movieId]), CancellationToken.None)).LtsPath;
            episodeLts = (await h.Mover.ArchiveFileAsync(new ArchiveFileRequest(e1, tvLib, [episodeId], seriesId, seasonId), CancellationToken.None)).LtsPath;
        }

        Assert.False(ArchiveGate.Current.IsEnabled); // stopping the first host unplugged the gate

        // ---- the LTS root now comes from the named configuration file, as in production
        var config = Path.Combine(root, "data", "config", JellyboostArchiveConfiguration.Key + ".xml");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        await using (var stream = File.Create(config))
        {
            new XmlSerializer(typeof(JellyboostArchiveConfiguration)).Serialize(stream, new JellyboostArchiveConfiguration { Enabled = true, LtsRoot = ltsRoot });
        }

        using var second = new ArchiveFactory(new ArchiveFactoryOptions(Enabled: false, Root: root));
        var h2 = new Harness(second, _out);
        _ = second.Services; // starts the host

        Assert.True(h2.Inv.IsEnabled);
        Assert.True(ArchiveGate.Current.IsEnabled);
        Assert.Equal(Path.GetFullPath(ltsRoot) + Path.DirectorySeparatorChar, h2.Inv.LtsPrefix);
        Assert.Equal(StorageTier.Lts, h2.Inv.GetByItem(movieId)!.Tier);
        Assert.Equal(movieLts, h2.Inv.ResolveServingPath(movieId, "stale"));
        Assert.True(h2.Inv.IsArchivedItem(episodeId));
        Assert.True(h2.Inv.HasArchivedFiles(seasonId));
        Assert.Equal(episodeLts, h2.Lib.GetItemById(episodeId)!.Path);

        second.Log.Reset();
        await h2.Scan();

        Assert.NotNull(h2.Lib.GetItemById(movieId));
        Assert.NotNull(h2.Lib.GetItemById(episodeId));
        Assert.NotNull(h2.Lib.GetItemById(seasonId));
        Assert.NotNull(h2.Lib.GetItemById(seriesId));
        Assert.True(second.Log.LtsHits.Count == 0, string.Join("\n", second.Log.LtsHits.Distinct()));
        Assert.Empty(second.Log.ArchiveProbes);
        _out.WriteLine($"after restart: LTS hits={second.Log.LtsHits.Count}, probes={second.Log.Probes}");
    }

    [Fact]
    public async Task ArchivingOff_IsStockJellyfin()
    {
        using var factory = new ArchiveFactory(new ArchiveFactoryOptions(Enabled: false));
        var h = new Harness(factory, _out);
        var lib = await h.AddLib("movies-off", CollectionTypeOptions.movies, "Movie");
        var file = Harness.MakeFake(Path.Combine(lib, "Off Movie (2017)", "Off Movie (2017).mkv"), 999);
        await h.Scan();
        var movie = (Video)h.Lib.FindByPath(file, false)!;

        // nothing is plugged in
        Assert.False(h.Inv.IsEnabled);
        Assert.False(ArchiveGate.Current.IsEnabled);
        Assert.IsType<NullArchiveInventory>(ArchiveGate.Current);
        var cfg = h.Services.GetRequiredService<MediaBrowser.Controller.Configuration.IServerConfigurationManager>()
            .GetConfiguration<JellyboostArchiveConfiguration>(JellyboostArchiveConfiguration.Key);
        Assert.False(cfg.Enabled);
        Assert.Equal(string.Empty, cfg.LtsRoot);
        Assert.Equal(20, cfg.ThrottleWhileStreamingMBps);

        // a path that would be LTS is just a path: a file that moved there is a missing file, and the scan removes the item
        var lts = Path.Combine(factory.Lts, "Off Movie (2017)", "Off Movie (2017).mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(lts)!);
        File.Move(file, lts);
        movie.Path = lts;
        await movie.UpdateToRepositoryAsync(ItemUpdateType.None, CancellationToken.None);
        await h.Scan();

        Assert.Null(h.Lib.GetItemById(movie.Id));
        _out.WriteLine("archiving off: the scan removed the item, as stock Jellyfin does");
    }

    [Fact]
    public async Task UpgradeMigration_LinkedChildren_KeepsArchivedItems()
    {
        // Jellyfin 12.0's MigrateLinkedChildren deletes every item whose path is outside every library location while all
        // locations are readable, and an archived item's path is on LTS. It runs before the archive gate is set.
        using var f = new ArchiveFactory(new ArchiveFactoryOptions(Enabled: true));
        var h = new Harness(f, _out);
        var lib = await h.AddLib("movies-migrate", CollectionTypeOptions.movies, "Movie");
        var archivedFile = Harness.MakeFake(Path.Combine(lib, "Archived Movie (2018)", "Archived Movie (2018).mkv"), 3331);
        var keptFile = Harness.MakeFake(Path.Combine(lib, "Library Movie (2018)", "Library Movie (2018).mkv"), 3332); // keeps the location readable
        await h.Scan();
        var archived = (Video)h.Lib.FindByPath(archivedFile, false)!;
        var kept = (Video)h.Lib.FindByPath(keptFile, false)!;
        var row = await h.Mover.ArchiveFileAsync(new ArchiveFileRequest(archivedFile, lib, [archived.Id]), CancellationToken.None);
        Assert.Equal(row.LtsPath, h.Lib.GetItemById(archived.Id)!.Path);

        // a plugin's own item, as Local Intros registers its intro videos: no folder, outside every library location
        var introFile = Harness.MakeFake(Path.Combine(f.Root, "intros", "intro.mp4"), 3333);
        var intro = new Video { Name = "intro", Path = introFile, Id = h.Lib.GetNewItemId(introFile, typeof(Video)) };
        h.Lib.CreateItem(intro, null);
        Assert.NotNull(h.Lib.GetItemById(intro.Id));

        ArchiveGate.Current = NullArchiveInventory.Instance; // as while migrations run: the hosted services have not started
        try
        {
            var type = typeof(Jellyfin.Server.Startup).Assembly.GetType("Jellyfin.Server.Migrations.Routines.MigrateLinkedChildren", throwOnError: true)!;
            var routine = ActivatorUtilities.CreateInstance(h.Services, type);
            type.GetMethod("Perform")!.Invoke(routine, null);
        }
        finally
        {
            f.MakeCurrent();
        }

        Assert.NotNull(h.Lib.GetItemById(archived.Id));
        Assert.NotNull(h.Lib.GetItemById(kept.Id));
        Assert.NotNull(h.Lib.GetItemById(intro.Id));
    }

    private sealed class Harness : ArchiveTestBase
    {
        public Harness(ArchiveFactory factory, ITestOutputHelper output)
            : base(factory, output)
        {
        }

        public ILibraryManager Lib => Library;

        public ArchiveInventory Inv => Inventory;

        public ArchiveService Mover => Archive;

        public IServiceProvider Services => _f.Services;

        public static string MakeFake(string path, int size) => Fake(path, size);

        public Task<string> AddLib(string name, CollectionTypeOptions type, params string[] types) => AddLibraryAsync(name, type, types);

        public Task Scan() => ScanAsync();

        public Task Seed(Video v) => SeedStreamsAsync(v);
    }
}
