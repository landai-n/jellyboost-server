using Jellyboost.Discover.Clients;
using Jellyboost.Discover.Feeds;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Live;

/// <summary>
/// Pushes the payload of <c>GET /Jellyboost/Discover/Live</c> (downloads, requests and title statuses) to the
/// sessions that subscribed with a <see cref="SessionMessageType.JellyboostDiscoverLiveStart"/> message
/// (<c>Data</c> is "initialDelayMs,intervalMs"), until they send <see cref="SessionMessageType.JellyboostDiscoverLiveStop"/>.
/// Stock Jellyfin clients never subscribe, so they never receive it.
/// </summary>
#pragma warning disable IDISP006 // the timer is disposed in DisposeAsyncCore, the base class is IAsyncDisposable
public class DiscoverLiveWebSocketListener : BasePeriodicWebSocketListener<JellyboostDiscoverLiveInfo, WebSocketListenerState>
{
    /// <summary>Subscription used when a client sends Start without data: no initial delay, every 5 s.</summary>
    private const string DefaultStartData = "0,5000";

    /// <summary>Granularity of the push: a subscriber gets data once its own interval has elapsed.</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    private readonly FeedService _feeds;
    private readonly object _timerLock = new();
    private Timer? _timer;
    private bool _disposed;

    public DiscoverLiveWebSocketListener(ILogger<DiscoverLiveWebSocketListener> logger, FeedService feeds)
        : base(logger)
    {
        _feeds = feeds;
    }

    protected override SessionMessageType Type => SessionMessageType.JellyboostDiscoverLive;

    protected override SessionMessageType StartType => SessionMessageType.JellyboostDiscoverLiveStart;

    protected override SessionMessageType StopType => SessionMessageType.JellyboostDiscoverLiveStop;

    /// <summary>Sends fresh data to every subscriber now (after a request, for instance).</summary>
    public void NotifyChanged() => SendData(true);

    /// <summary>The household view (no user); the base class calls <see cref="GetDataToSendForConnection"/> instead.</summary>
    protected override Task<JellyboostDiscoverLiveInfo> GetDataToSend() => GetLiveAsync(null);

    /// <summary>Titles in the subscriber's own language: the payload is built for each connection (titles are cached per language).</summary>
    protected override Task<JellyboostDiscoverLiveInfo> GetDataToSendForConnection(IWebSocketConnection connection)
    {
        var user = connection.AuthorizationInfo?.UserId ?? Guid.Empty;
        return GetLiveAsync(user == Guid.Empty ? null : user.ToString("N"));
    }

    private async Task<JellyboostDiscoverLiveInfo> GetLiveAsync(string? jellyfinUserId)
    {
        try
        {
            return await _feeds.GetLiveAsync(jellyfinUserId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ServiceException e)
        {
            // not configured or upstream down: stay subscribed and say nothing is going on
            Logger.LogDebug("Jellyboost Discover live data unavailable: {Message}", e.Message);
            return new JellyboostDiscoverLiveInfo();
        }
    }

    protected override void Start(WebSocketMessageInfo message)
    {
        // every authenticated user may subscribe, like the Live endpoint
        if (message.Connection.AuthorizationInfo.User is null && !message.Connection.AuthorizationInfo.IsApiKey)
        {
            throw new AuthenticationException("User must be authenticated to subscribe to Discover live updates.");
        }

        // the base class parses Data as "initialDelayMs,intervalMs" and throws without it
        if (string.IsNullOrWhiteSpace(message.Data))
        {
            message.Data = DefaultStartData;
        }

        base.Start(message);
        EnsureTimer();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        Timer? timer;
        lock (_timerLock)
        {
            _disposed = true;
            timer = _timer;
            _timer = null;
        }

        if (timer is not null)
        {
            await timer.DisposeAsync().ConfigureAwait(false);
        }

        await base.DisposeAsyncCore().ConfigureAwait(false);
    }

    private void EnsureTimer()
    {
        lock (_timerLock)
        {
            if (_timer is null && !_disposed)
            {
                // the base class only sends when asked to: tick, and it filters by each subscriber's interval
                _timer = new Timer(_ => SendData(false), null, Tick, Tick);
            }
        }
    }
}
