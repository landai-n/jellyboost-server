using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Feeds;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;

namespace Jellyboost.Discover;

/// <summary>Clears the caches when the admin saves the <c>jellyboost-discover</c> settings.</summary>
public class DiscoverConfigWatcher : IHostedService
{
    private readonly FeedService _feeds;
    private readonly IConfigurationManager _configuration;

    public DiscoverConfigWatcher(FeedService feeds, MediaBrowser.Controller.Configuration.IServerConfigurationManager configuration)
    {
        _feeds = feeds;
        _configuration = configuration;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _configuration.NamedConfigurationUpdated += OnUpdated;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _configuration.NamedConfigurationUpdated -= OnUpdated;
        return Task.CompletedTask;
    }

    private void OnUpdated(object? sender, ConfigurationUpdateEventArgs e)
    {
        if (string.Equals(e.Key, JellyboostDiscoverConfiguration.Key, StringComparison.OrdinalIgnoreCase))
        {
            _feeds.ClearCaches();
        }
    }
}
