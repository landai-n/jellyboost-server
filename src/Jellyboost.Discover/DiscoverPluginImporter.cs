using System.Text.Json;
using System.Xml.Serialization;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Storage;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover;

/// <summary>What <see cref="DiscoverPluginImporter"/> did.</summary>
public class DiscoverImportResult
{
    /// <summary>The marker was already there: nothing was looked at.</summary>
    public bool AlreadyDone { get; set; }

    /// <summary>Nothing of the plugin was found, so no marker was written.</summary>
    public bool NothingFound { get; set; }

    public bool ConfigImported { get; set; }

    public List<string> StateImported { get; } = new();

    public bool PluginDisabled { get; set; }
}

/// <summary>
/// One-time import from the standalone Discoverr plugin: its settings (<c>Jellyfin.Plugin.Discoverr.xml</c>) and its
/// JSON state files, then the plugin is disabled so both UIs do not show. Idempotent: guarded by a row in the
/// <c>ImportMarkers</c> table of <c>jellyboost.db</c>; never overwrites settings the admin already saved or state
/// tables that already hold data; tolerates missing or corrupt files.
/// </summary>
public class DiscoverPluginImporter
{
    /// <summary>Key of the row in <c>ImportMarkers</c>.</summary>
    public const string MarkerKey = "discoverr-plugin";

    /// <summary>Id of the Discoverr plugin (<c>Plugin.PluginGuid</c> in nas/discoverr, meta.json "guid").</summary>
    public static readonly Guid PluginId = new("4f0b7c2e-9a51-4d8e-b6b3-2c7d1e5a9f30");

    /// <summary>File name of the plugin's settings, in <see cref="IApplicationPaths.PluginConfigurationsPath"/>.</summary>
    public const string PluginConfigurationFile = "Jellyfin.Plugin.Discoverr.xml";

    /// <summary>Folder name of the plugin's data (its StateStore directory), in <see cref="IApplicationPaths.PluginsPath"/>.</summary>
    public const string PluginDataFolder = "Jellyfin.Plugin.Discoverr";

    private readonly IServerConfigurationManager _configuration;
    private readonly IApplicationPaths _paths;
    private readonly IPluginManager _plugins;
    private readonly StateStore _store;
    private readonly JellyboostDatabase _database;
    private readonly ILogger<DiscoverPluginImporter> _logger;

    public DiscoverPluginImporter(
        IServerConfigurationManager configuration,
        IApplicationPaths paths,
        IPluginManager plugins,
        StateStore store,
        JellyboostDatabase database,
        ILogger<DiscoverPluginImporter> logger)
    {
        _configuration = configuration;
        _paths = paths;
        _plugins = plugins;
        _store = store;
        _database = database;
        _logger = logger;
    }

    private string PluginConfigPath => Path.Combine(_paths.PluginConfigurationsPath, PluginConfigurationFile);

    private string PluginDataPath => Path.Combine(_paths.PluginsPath, PluginDataFolder);

    private string NewConfigPath => Path.Combine(_paths.ConfigurationDirectoryPath, JellyboostDiscoverConfiguration.Key + ".xml");

    public async Task<DiscoverImportResult> RunAsync(CancellationToken ct)
    {
        var result = new DiscoverImportResult();
        await _database.EnsureMigratedAsync(ct).ConfigureAwait(false);
        if (HasMarker())
        {
            result.AlreadyDone = true;
            return result;
        }

        var plugin = _plugins.Plugins.FirstOrDefault(p => p.Id.Equals(PluginId));
        var hasConfig = File.Exists(PluginConfigPath);
        var stateFiles = new[] { "titlemap.json", "top10.json", "requests.json", "catalog.json", "foryou.json" }
            .Where(f => File.Exists(Path.Combine(PluginDataPath, f)))
            .ToList();
        if (plugin is null && !hasConfig && stateFiles.Count == 0)
        {
            result.NothingFound = true;
            return result;
        }

        _logger.LogInformation("Jellyboost Discover: importing from the Discoverr plugin (settings: {Config}, state files: {Files})", hasConfig, stateFiles.Count);

        if (hasConfig)
        {
            result.ConfigImported = ImportConfiguration();
        }

        foreach (var file in stateFiles)
        {
            if (ImportState(file))
            {
                result.StateImported.Add(file);
            }
        }

        if (plugin is not null)
        {
            result.PluginDisabled = DisablePlugin(plugin);
        }

        WriteMarker(result);
        return result;
    }

    private bool HasMarker()
    {
        using var db = _database.CreateContext();
        return db.ImportMarkers.AsNoTracking().Any(m => m.Key == MarkerKey);
    }

    private void WriteMarker(DiscoverImportResult result)
    {
        using var db = _database.CreateContext();
        db.ImportMarkers.Add(new ImportMarker
        {
            Key = MarkerKey,
            At = DateTime.UtcNow,
            Details = $"config={result.ConfigImported}; state=[{string.Join(", ", result.StateImported)}]; pluginDisabled={result.PluginDisabled}",
        });
        db.SaveChanges();
    }

    private static string Serialize(JellyboostDiscoverConfiguration config)
    {
        using var writer = new StringWriter();
        new XmlSerializer(typeof(JellyboostDiscoverConfiguration)).Serialize(writer, config);
        return writer.ToString();
    }

    /// <summary>True when the admin saved nothing yet: no file, or one that holds only defaults.</summary>
    private bool IsUntouched()
    {
        if (!File.Exists(NewConfigPath))
        {
            return true;
        }

        var current = (JellyboostDiscoverConfiguration)_configuration.GetConfiguration(JellyboostDiscoverConfiguration.Key);
        return Serialize(current) == Serialize(new JellyboostDiscoverConfiguration());
    }

    private bool ImportConfiguration()
    {
        if (!IsUntouched())
        {
            _logger.LogInformation("Jellyboost Discover: {Key} was already saved, the plugin settings are not imported", JellyboostDiscoverConfiguration.Key);
            return false;
        }

        try
        {
            // same property names as the plugin's PluginConfiguration; only the root element differs
            var serializer = new XmlSerializer(typeof(JellyboostDiscoverConfiguration), new XmlRootAttribute("PluginConfiguration"));
            using var stream = File.OpenRead(PluginConfigPath);
            using var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
            var imported = (JellyboostDiscoverConfiguration?)serializer.Deserialize(reader);
            if (imported is null)
            {
                return false;
            }

            _configuration.SaveConfiguration(JellyboostDiscoverConfiguration.Key, imported);
            _logger.LogInformation("Jellyboost Discover: settings imported from {Path}", PluginConfigPath);
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Jellyboost Discover: cannot read the plugin settings {Path}: {Message}", PluginConfigPath, e.Message);
            return false;
        }
    }

    private T? Read<T>(string file)
        where T : class
    {
        var path = Path.Combine(PluginDataPath, file);
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path));
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Jellyboost Discover: cannot read {Path}, skipped: {Message}", path, e.Message);
            return null;
        }
    }

    private bool ImportState(string file)
    {
        switch (file)
        {
            case "titlemap.json":
                if (_store.LoadTitleMap().Count == 0 && Read<Dictionary<string, int>>(file) is { Count: > 0 } map)
                {
                    _store.SaveTitleMap(map);
                    return true;
                }

                return false;
            case "top10.json":
                var current = _store.LoadTop10();
                if (current.Entries.Count == 0 && current.Region.Length == 0 && Read<Top10Snapshot>(file) is { } top10)
                {
                    _store.SaveTop10(top10);
                    return true;
                }

                return false;
            case "requests.json":
                if (_store.LoadRequests().Count == 0 && Read<Dictionary<string, RequestRecord>>(file) is { Count: > 0 } requests)
                {
                    _store.SaveRequests(requests);
                    return true;
                }

                return false;
            case "catalog.json":
                var catalog = _store.LoadCatalog();
                if (catalog.LastRun is null && catalog.Baselines.Count == 0 && catalog.FirstSeen.Count == 0 && Read<CatalogState>(file) is { } state)
                {
                    _store.SaveCatalog(state);
                    return true;
                }

                return false;
            case "foryou.json":
                if (_store.LoadForYou().Count == 0 && Read<Dictionary<string, ForYouEntry>>(file) is { Count: > 0 } forYou)
                {
                    _store.SaveForYou(forYou);
                    return true;
                }

                return false;
            default:
                return false;
        }
    }

    private bool DisablePlugin(LocalPlugin plugin)
    {
        if (plugin.Manifest.Status == PluginStatus.Disabled)
        {
            return false;
        }

        try
        {
            _plugins.DisablePlugin(plugin);
            _logger.LogWarning("Jellyboost Discover: the Discoverr plugin ({Id}) is now disabled, so it does not show next to Jellyboost Discover. It stays active until Jellyfin restarts, and Jellyfin then removes its folder (its saved data in plugins/Jellyfin.Plugin.Discoverr is kept).", PluginId);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning("Jellyboost Discover: cannot disable the Discoverr plugin, disable it in Dashboard > Plugins: {Message}", e.Message);
            return false;
        }
    }
}
