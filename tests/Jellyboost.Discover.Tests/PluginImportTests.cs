using Emby.Server.Implementations;
using Emby.Server.Implementations.Configuration;
using Emby.Server.Implementations.Serialization;
using Jellyboost.Data;
using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Storage;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyboost.Discover.Tests;

public sealed class PluginImportTests : IDisposable
{
    private const string PluginXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
          <TmdbToken>plugin-token</TmdbToken>
          <MetadataLanguage>fr</MetadataLanguage>
          <RadarrUrl>http://radarr:7878</RadarrUrl>
          <RadarrApiKey>rk</RadarrApiKey>
          <RadarrQualityProfileId>4</RadarrQualityProfileId>
          <RadarrRootFolder>/movies</RadarrRootFolder>
          <RadarrMinimumAvailability>inCinemas</RadarrMinimumAvailability>
          <SonarrUrl>http://sonarr:8989</SonarrUrl>
          <SonarrApiKey>sk</SonarrApiKey>
          <SonarrQualityProfileId>5</SonarrQualityProfileId>
          <SonarrRootFolder>/tv</SonarrRootFolder>
          <RequestUsers><string>u1</string><string>u2</string></RequestUsers>
          <Region>BE</Region>
          <NewReleaseDays>30</NewReleaseDays>
          <RecentlyAddedDays>7</RecentlyAddedDays>
          <MinVoteCount>50</MinVoteCount>
          <ShowOnHome>false</ShowOnHome>
          <HomePosition>2</HomePosition>
          <RecommendationsOnHome>false</RecommendationsOnHome>
          <RecommendationsInDiscover>false</RecommendationsInDiscover>
          <Services><ServiceConfig><ProviderId>8</ProviderId><Name>Netflix</Name><Enabled>false</Enabled></ServiceConfig></Services>
          <Rows><RowConfig><Kind>top10</Kind><ProviderId>8</ProviderId><MediaType>tv</MediaType><Enabled>false</Enabled></RowConfig></Rows>
        </PluginConfiguration>
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "jellyboost-import-" + Guid.NewGuid().ToString("N"));
    private readonly TestDatabase _db = new();
    private readonly Mock<IPluginManager> _plugins = new();
    private readonly ServerApplicationPaths _paths;
    private readonly ServerConfigurationManager _configuration;

    public PluginImportTests()
    {
        foreach (var d in new[] { "logs", "config", "cache", "web", "plugins/configurations", "plugins/Jellyfin.Plugin.Discoverr" })
        {
            Directory.CreateDirectory(Path.Combine(_root, d));
        }

        _paths = new ServerApplicationPaths(_root, Path.Combine(_root, "logs"), Path.Combine(_root, "config"), Path.Combine(_root, "cache"), Path.Combine(_root, "web"));
        _configuration = new ServerConfigurationManager(_paths, NullLoggerFactory.Instance, new MyXmlSerializer());
        _configuration.AddParts(new MediaBrowser.Common.Configuration.IConfigurationFactory[] { new DiscoverConfigurationFactory() });
        _plugins.Setup(p => p.Plugins).Returns(new[] { Plugin(PluginStatus.Active) });
    }

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static LocalPlugin Plugin(PluginStatus status)
        => new("/plugins/Discoverr_1.1.0.0", true, new PluginManifest { Id = DiscoverPluginImporter.PluginId, Name = "Discoverr", Status = status, Version = "1.1.0.0" });

    private DiscoverPluginImporter NewImporter(StateStore? store = null)
        => new(_configuration, _paths, _plugins.Object, store ?? _db.NewStore(), _db.Database, NullLogger<DiscoverPluginImporter>.Instance);

    private void WritePluginConfig() => File.WriteAllText(Path.Combine(_paths.PluginConfigurationsPath, "Jellyfin.Plugin.Discoverr.xml"), PluginXml);

    private void WriteState(string file, string json) => File.WriteAllText(Path.Combine(_paths.PluginsPath, "Jellyfin.Plugin.Discoverr", file), json);

    private void WriteAllState()
    {
        WriteState("titlemap.json", """{"movie|a":1,"tv|b":2}""");
        WriteState("top10.json", """{"Region":"FR","Week":"2026-10-18","FetchedAt":"2026-11-03T08:00:00Z","Entries":[{"MediaType":"tv","Rank":1,"ShowTitle":"Wednesday","SeasonTitle":null,"TmdbId":119051}]}""");
        WriteState("requests.json", """{"tv:1":{"UserId":"u1","UserName":"alice","At":"2026-11-01T10:00:00Z","Seasons":[1,2],"SearchedAt":null}}""");
        WriteState("catalog.json", """{"LastRun":"2026-11-03","Baselines":{"8:movie":"2026-11-01"},"FirstSeen":{"8:movie":{"1":null,"4":"2026-11-03"}}}""");
        WriteState("foryou.json", """{"u:all:True:fr":{"At":"2026-11-03T00:00:00Z","Signature":"1-2-3","Page":{"items":[{"tmdbId":7,"mediaType":"tv","title":"Carrie"}],"page":1,"totalPages":1}}}""");
    }

    [Fact]
    public async Task ImportsSettingsStateAndDisablesThePlugin()
    {
        WritePluginConfig();
        WriteAllState();

        var result = await NewImporter().RunAsync(CancellationToken.None);

        Assert.True(result.ConfigImported);
        Assert.Equal(5, result.StateImported.Count);
        Assert.True(result.PluginDisabled);
        _plugins.Verify(p => p.DisablePlugin(It.Is<LocalPlugin>(l => l.Id.Equals(DiscoverPluginImporter.PluginId))), Times.Once);

        var cfg = (JellyboostDiscoverConfiguration)_configuration.GetConfiguration(JellyboostDiscoverConfiguration.Key);
        Assert.Equal(("plugin-token", "fr", "BE", 30, false, 2), (cfg.TmdbToken, cfg.MetadataLanguage, cfg.Region, cfg.NewReleaseDays, cfg.ShowOnHome, cfg.HomePosition));
        Assert.Equal(("http://radarr:7878", "rk", 4, "/movies", "inCinemas"), (cfg.RadarrUrl, cfg.RadarrApiKey, cfg.RadarrQualityProfileId, cfg.RadarrRootFolder, cfg.RadarrMinimumAvailability));
        Assert.Equal(new[] { "u1", "u2" }, cfg.RequestUsers);
        Assert.Equal("https://api.themoviedb.org/3", cfg.TmdbBaseUrl);
        Assert.False(Assert.Single(cfg.Services).Enabled);
        Assert.Equal("tv", Assert.Single(cfg.Rows).MediaType);
        Assert.True(File.Exists(Path.Combine(_root, "config", "jellyboost-discover.xml")));

        var store = _db.NewStore();
        Assert.Equal(2, store.LoadTitleMap().Count);
        var top10 = store.LoadTop10();
        Assert.Equal(("FR", "2026-10-18"), (top10.Region, top10.Week));
        Assert.Equal(119051, Assert.Single(top10.Entries).TmdbId);
        var request = store.LoadRequests()["tv:1"];
        Assert.Equal(("u1", "alice"), (request.UserId, request.UserName));
        Assert.Equal(new[] { 1, 2 }, request.Seasons);
        var catalog = store.LoadCatalog();
        Assert.Equal("2026-11-03", catalog.LastRun);
        Assert.Equal("2026-11-03", catalog.FirstSeen["8:movie"][4]);
        Assert.Equal("Carrie", store.LoadForYou()["u:all:True:fr"].Page.Items.Single().Title);

        // the plugin's files are kept
        Assert.True(File.Exists(Path.Combine(_paths.PluginConfigurationsPath, "Jellyfin.Plugin.Discoverr.xml")));
        Assert.True(File.Exists(Path.Combine(_paths.PluginsPath, "Jellyfin.Plugin.Discoverr", "titlemap.json")));
    }

    [Fact]
    public async Task SecondRunIsANoOp()
    {
        WritePluginConfig();
        WriteAllState();
        await NewImporter().RunAsync(CancellationToken.None);

        // the admin edits afterwards; a rerun (restart) must not bring the plugin's values back
        var edited = (JellyboostDiscoverConfiguration)_configuration.GetConfiguration(JellyboostDiscoverConfiguration.Key);
        edited.Region = "CH";
        _configuration.SaveConfiguration(JellyboostDiscoverConfiguration.Key, edited);
        _db.NewStore().SaveTitleMap(new() { ["movie|z"] = 9 });

        var second = await NewImporter().RunAsync(CancellationToken.None);

        Assert.True(second.AlreadyDone);
        Assert.False(second.ConfigImported);
        Assert.Empty(second.StateImported);
        Assert.Equal("CH", ((JellyboostDiscoverConfiguration)_configuration.GetConfiguration(JellyboostDiscoverConfiguration.Key)).Region);
        Assert.Equal(new[] { "movie|z" }, _db.NewStore().LoadTitleMap().Keys);
        _plugins.Verify(p => p.DisablePlugin(It.IsAny<LocalPlugin>()), Times.Once);
        using var db = _db.Database.CreateContext();
        var marker = Assert.Single(db.ImportMarkers.AsNoTracking().ToList());
        Assert.Equal(DiscoverPluginImporter.MarkerKey, marker.Key);
    }

    [Fact]
    public async Task EditedSettingsAndFilledTablesAreNeverOverwritten()
    {
        WritePluginConfig();
        WriteAllState();
        _configuration.SaveConfiguration(JellyboostDiscoverConfiguration.Key, new JellyboostDiscoverConfiguration { Region = "CH", TmdbToken = "mine" });
        _db.NewStore().SaveTitleMap(new() { ["movie|mine"] = 5 });

        var result = await NewImporter().RunAsync(CancellationToken.None);

        Assert.False(result.ConfigImported);
        var cfg = (JellyboostDiscoverConfiguration)_configuration.GetConfiguration(JellyboostDiscoverConfiguration.Key);
        Assert.Equal(("CH", "mine"), (cfg.Region, cfg.TmdbToken));
        Assert.DoesNotContain("titlemap.json", result.StateImported);
        Assert.Equal(new[] { "movie|mine" }, _db.NewStore().LoadTitleMap().Keys);
        Assert.Contains("requests.json", result.StateImported);
    }

    [Fact]
    public async Task ASavedFileWithOnlyDefaultsCountsAsUntouched()
    {
        WritePluginConfig();
        _configuration.SaveConfiguration(JellyboostDiscoverConfiguration.Key, new JellyboostDiscoverConfiguration());

        var result = await NewImporter().RunAsync(CancellationToken.None);

        Assert.True(result.ConfigImported);
        Assert.Equal("BE", ((JellyboostDiscoverConfiguration)_configuration.GetConfiguration(JellyboostDiscoverConfiguration.Key)).Region);
    }

    [Fact]
    public async Task MissingAndCorruptFilesAreTolerated()
    {
        WriteState("titlemap.json", "{ not json");
        WriteState("requests.json", """{"tv:1":{"UserId":"u1","At":"2026-11-01T10:00:00Z","Seasons":[]}}""");

        var result = await NewImporter().RunAsync(CancellationToken.None);

        Assert.False(result.ConfigImported);
        Assert.Equal(new[] { "requests.json" }, result.StateImported);
        Assert.Empty(_db.NewStore().LoadTitleMap());
        Assert.Single(_db.NewStore().LoadRequests());
    }

    [Fact]
    public async Task NothingToImportWritesNoMarker()
    {
        _plugins.Setup(p => p.Plugins).Returns(Array.Empty<LocalPlugin>());

        var result = await NewImporter().RunAsync(CancellationToken.None);

        Assert.True(result.NothingFound);
        using var db = _db.Database.CreateContext();
        Assert.Empty(db.ImportMarkers.AsNoTracking().ToList());
        _plugins.Verify(p => p.DisablePlugin(It.IsAny<LocalPlugin>()), Times.Never);
    }

    [Fact]
    public async Task AnAlreadyDisabledPluginIsLeftAlone()
    {
        _plugins.Setup(p => p.Plugins).Returns(new[] { Plugin(PluginStatus.Disabled) });
        WritePluginConfig();

        var result = await NewImporter().RunAsync(CancellationToken.None);

        Assert.True(result.ConfigImported);
        Assert.False(result.PluginDisabled);
        _plugins.Verify(p => p.DisablePlugin(It.IsAny<LocalPlugin>()), Times.Never);
    }
}
