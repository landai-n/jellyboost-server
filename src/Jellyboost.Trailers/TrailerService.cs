using System.Collections.Concurrent;
using System.Threading.Channels;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Trailers;

/// <summary>
/// Keeps a preview trailer for each movie and series: queues an item when its metadata arrives (the trailer links come with the
/// first refresh, after the item is added), deletes its trailer when it leaves the library, and downloads one trailer at a time.
/// </summary>
public sealed class TrailerService : IHostedService, IDisposable
{
    private readonly ILibraryManager _library;
    private readonly TrailerStore _store;
    private readonly TrailerFetcher _fetcher;
    private readonly ILogger<TrailerService> _logger;
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, byte> _queued = new();
    private readonly ConcurrentStack<Guid> _urgent = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;

    /// <summary>Initializes a new instance of the <see cref="TrailerService"/> class.</summary>
    /// <param name="library">The library manager.</param>
    /// <param name="store">The trailer store.</param>
    /// <param name="fetcher">The fetcher.</param>
    /// <param name="logger">The logger.</param>
    public TrailerService(ILibraryManager library, TrailerStore store, TrailerFetcher fetcher, ILogger<TrailerService> logger)
    {
        _library = library;
        _store = store;
        _fetcher = fetcher;
        _logger = logger;
    }

    /// <summary>Gets or sets the pause between two downloads, to stay a modest client of YouTube.</summary>
    public TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets how many of an item's trailers are tried, in order, until one is stored.</summary>
    public static int MaxTries => 3;

    /// <summary>Gets the number of items waiting for their trailer.</summary>
    public int Pending => _queued.Count;

    /// <summary>Whether an item is one that gets a preview trailer.</summary>
    /// <param name="item">The item.</param>
    /// <returns>Whether.</returns>
    public static bool Previewed(BaseItem item) => item is Movie or Series;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _library.ItemUpdated += OnItemUpdated;
        _library.ItemAdded += OnItemUpdated;
        _library.ItemRemoved += OnItemRemoved;
        _worker = Task.Run(() => WorkAsync(_stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemUpdated -= OnItemUpdated;
        _library.ItemAdded -= OnItemUpdated;
        _library.ItemRemoved -= OnItemRemoved;
        await _stop.CancelAsync().ConfigureAwait(false);
        _queue.Writer.TryComplete();
        if (_worker is not null)
        {
            try
            {
                await _worker.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // shutting down
            }
        }
    }

    /// <summary>Queues an item when it needs its trailer.</summary>
    /// <param name="item">The item.</param>
    /// <returns>Whether it was queued.</returns>
    public bool Consider(BaseItem item)
    {
        if (!Previewed(item) || !_store.Settings.Enabled || _queued.ContainsKey(item.Id))
        {
            return false;
        }

        if (!_store.Needs(item.Id, YouTube.VideoIds(item.RemoteTrailers), DateTime.UtcNow))
        {
            return false;
        }

        if (_queued.TryAdd(item.Id, 0))
        {
            _queue.Writer.TryWrite(item.Id);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Fetches an item's trailer next, ahead of the queue (someone is looking at its card: the next preview gets the stored file
    /// instead of YouTube's player). Does nothing when the trailer is stored, recently failed, or the item has none.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>Whether it was moved to the front.</returns>
    public bool Prioritize(BaseItem item)
    {
        if (!Previewed(item) || !_store.Settings.Enabled || !_store.Needs(item.Id, YouTube.VideoIds(item.RemoteTrailers), DateTime.UtcNow))
        {
            return false;
        }

        _urgent.Push(item.Id);
        // wakes the worker; the empty id means "look at the urgent ones"
        _queue.Writer.TryWrite(Guid.Empty);
        return true;
    }

    /// <summary>Queues every movie and series missing its trailer, and deletes the trailers of items no longer in the library.</summary>
    /// <returns>How many were queued and how many removed.</returns>
    public (int Queued, int Removed) Reconcile()
    {
        var items = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            Recursive = true,
            IsVirtualItem = false,
        });

        var queued = _store.Settings.Enabled ? items.Count(Consider) : 0;
        var present = items.Select(i => i.Id).ToHashSet();
        var removed = 0;
        foreach (var id in _store.StoredIds().Where(id => !present.Contains(id)))
        {
            _store.Delete(id);
            removed++;
        }

        return (queued, removed);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stop.Dispose();
    }

    private async Task WorkAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var id in _queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // the cards being looked at first, most recent first
                while (_urgent.TryPop(out var urgent))
                {
                    await ProcessAsync(urgent, cancellationToken).ConfigureAwait(false);
                }

                if (!id.Equals(Guid.Empty))
                {
                    await ProcessAsync(id, cancellationToken).ConfigureAwait(false);
                    _queued.TryRemove(id, out _);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    private async Task ProcessAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            // read again: the item may have left, changed trailer, or been fetched while it waited
            if (_store.Settings.Enabled && _library.GetItemById(id) is { } item
                && YouTube.VideoIds(item.RemoteTrailers) is { Count: > 0 } videos
                && _store.Needs(id, videos, DateTime.UtcNow))
            {
                // a removed or blocked video: the item's next trailer
                foreach (var video in videos.Take(MaxTries))
                {
                    var stored = await _fetcher.FetchAsync(id, video, cancellationToken).ConfigureAwait(false);
                    await Task.Delay(Pause, cancellationToken).ConfigureAwait(false);
                    if (stored)
                    {
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Preview trailer of {Item} failed", id);
        }
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            Consider(e.Item);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not consider {Item} for a preview trailer", e.Item.Id);
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (Previewed(e.Item))
        {
            _store.Delete(e.Item.Id);
        }
    }
}
