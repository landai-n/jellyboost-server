using Emby.Server.Implementations;
using Emby.Server.Implementations.Configuration;
using Emby.Server.Implementations.Serialization;
using Jellyboost.Discover.Configuration;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyboost.Discover.Tests;

public sealed class ConfigurationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jellyboost-config-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private ServerConfigurationManager NewManager()
    {
        foreach (var d in new[] { "logs", "config", "cache", "web" })
        {
            Directory.CreateDirectory(Path.Combine(_root, d));
        }

        var paths = new ServerApplicationPaths(_root, Path.Combine(_root, "logs"), Path.Combine(_root, "config"), Path.Combine(_root, "cache"), Path.Combine(_root, "web"));
        var manager = new ServerConfigurationManager(paths, NullLoggerFactory.Instance, new MyXmlSerializer());
        manager.AddParts(new IConfigurationFactory[] { new DiscoverConfigurationFactory() });
        return manager;
    }

    [Fact]
    public void FactoryRegistersTheNamedConfiguration()
    {
        var store = Assert.Single(new DiscoverConfigurationFactory().GetConfigurations());
        Assert.Equal("jellyboost-discover", store.Key);
        Assert.Equal(typeof(JellyboostDiscoverConfiguration), store.ConfigurationType);
    }

    [Fact]
    public void UnsavedConfigurationHasDefaults()
    {
        var cfg = NewManager().GetConfiguration<JellyboostDiscoverConfiguration>(JellyboostDiscoverConfiguration.Key);
        Assert.Equal("FR", cfg.Region);
        Assert.Equal("https://api.themoviedb.org/3", cfg.TmdbBaseUrl);
        Assert.True(cfg.ShowOnHome);
        Assert.Equal(-1, cfg.HomePosition);
        Assert.Equal(90, cfg.NewReleaseDays);
        Assert.Equal("released", cfg.RadarrMinimumAvailability);
        Assert.Empty(cfg.Services);
        Assert.Equal(7, cfg.EffectiveServices().Count);
    }

    [Fact]
    public void SaveWritesJellyboostDiscoverXmlAndReloads()
    {
        var manager = NewManager();
        var cfg = new JellyboostDiscoverConfiguration
        {
            TmdbToken = "tok",
            TmdbBaseUrl = "http://localhost:9999/3",
            MetadataLanguage = "fr",
            RadarrUrl = "http://radarr:7878",
            RadarrApiKey = "rk",
            RadarrQualityProfileId = 4,
            RadarrRootFolder = "/movies",
            RadarrMinimumAvailability = "inCinemas",
            SonarrUrl = "http://sonarr:8989",
            SonarrApiKey = "sk",
            SonarrQualityProfileId = 5,
            SonarrRootFolder = "/tv",
            RequestUsers = { "u1", "u2" },
            Region = "BE",
            NewReleaseDays = 30,
            RecentlyAddedDays = 7,
            MinVoteCount = 50,
            ShowOnHome = false,
            HomePosition = 2,
            RecommendationsOnHome = false,
            RecommendationsInDiscover = false,
            Services = { new() { ProviderId = 8, Name = "Netflix", Enabled = false } },
            Rows = { new() { Kind = RowKinds.Top10, ProviderId = 8, MediaType = "tv", Enabled = false } },
        };

        manager.SaveConfiguration(JellyboostDiscoverConfiguration.Key, cfg);

        var file = Path.Combine(_root, "config", "jellyboost-discover.xml");
        Assert.True(File.Exists(file));

        // a new manager (restart) reads the same values back
        var back = NewManager().GetConfiguration<JellyboostDiscoverConfiguration>(JellyboostDiscoverConfiguration.Key);
        Assert.Equal(("tok", "http://localhost:9999/3", "fr"), (back.TmdbToken, back.TmdbBaseUrl, back.MetadataLanguage));
        Assert.Equal(("http://radarr:7878", "rk", 4, "/movies", "inCinemas"), (back.RadarrUrl, back.RadarrApiKey, back.RadarrQualityProfileId, back.RadarrRootFolder, back.RadarrMinimumAvailability));
        Assert.Equal(("http://sonarr:8989", "sk", 5, "/tv"), (back.SonarrUrl, back.SonarrApiKey, back.SonarrQualityProfileId, back.SonarrRootFolder));
        Assert.Equal(new[] { "u1", "u2" }, back.RequestUsers);
        Assert.Equal(("BE", 30, 7, 50, false, 2, false, false), (back.Region, back.NewReleaseDays, back.RecentlyAddedDays, back.MinVoteCount, back.ShowOnHome, back.HomePosition, back.RecommendationsOnHome, back.RecommendationsInDiscover));
        var service = Assert.Single(back.Services);
        Assert.Equal((8, "Netflix", false), (service.ProviderId, service.Name, service.Enabled));
        var row = Assert.Single(back.Rows);
        Assert.Equal((RowKinds.Top10, 8, "tv", false), (row.Kind, row.ProviderId, row.MediaType, row.Enabled));
    }

    [Fact]
    public void SavingRaisesNamedConfigurationUpdatedForTheKey()
    {
        var manager = NewManager();
        var keys = new List<string>();
        manager.NamedConfigurationUpdated += (_, e) => keys.Add(e.Key);

        manager.SaveConfiguration(JellyboostDiscoverConfiguration.Key, new JellyboostDiscoverConfiguration());

        Assert.Equal(new[] { "jellyboost-discover" }, keys);
    }

    [Fact]
    public void TmdbBaseUrlFallsBackToTheRealApiWhenBlank()
    {
        Assert.Equal("https://api.themoviedb.org/3", DiscoverServiceCollectionExtensions.TmdbOptionsOf(new JellyboostDiscoverConfiguration { TmdbBaseUrl = " " }).Url);
        Assert.Equal("http://stub/3", DiscoverServiceCollectionExtensions.TmdbOptionsOf(new JellyboostDiscoverConfiguration { TmdbBaseUrl = "http://stub/3", TmdbToken = "t" }).Url);
    }
}
