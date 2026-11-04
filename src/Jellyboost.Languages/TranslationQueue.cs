using System.Threading.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Jellyfin.Data.Events;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Languages;

/// <summary>
/// Keeps translations in step with the library: after a metadata refresh the item is fetched again (unless that was done
/// less than a day ago, so a scan does not ask TMDB twice), and a removed item loses its translations. Refreshes come in
/// bursts during a scan, so they are collected for a few seconds and fetched one by one in the background.
/// </summary>
public sealed class TranslationQueue : IHostedService, IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RefreshAge = TimeSpan.FromDays(1);

    private readonly IProviderManager _providers;
    private readonly ILibraryManager _library;
    private readonly UserLanguageStore _users;
    private readonly TranslationFetcher _fetcher;
    private readonly TranslationIndex _index;
    private readonly ILogger<TranslationQueue> _logger;
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private Task _worker = Task.CompletedTask;

    /// <summary>Initializes a new instance of the <see cref="TranslationQueue"/> class.</summary>
    /// <param name="providers">The provider manager (refresh events).</param>
    /// <param name="library">The library manager (removal events, items).</param>
    /// <param name="users">The languages people read.</param>
    /// <param name="fetcher">The fetcher.</param>
    /// <param name="index">The translations.</param>
    /// <param name="logger">The logger.</param>
    public TranslationQueue(IProviderManager providers, ILibraryManager library, UserLanguageStore users, TranslationFetcher fetcher, TranslationIndex index, ILogger<TranslationQueue> logger)
    {
        _providers = providers;
        _library = library;
        _users = users;
        _fetcher = fetcher;
        _index = index;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _providers.RefreshCompleted += OnRefreshCompleted;
        _library.ItemRemoved += OnItemRemoved;
        _worker = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _providers.RefreshCompleted -= OnRefreshCompleted;
        _library.ItemRemoved -= OnItemRemoved;
        await _stop.CancelAsync().ConfigureAwait(false);
        _queue.Writer.TryComplete();
        try
        {
            await _worker.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <inheritdoc />
    public void Dispose() => _stop.Dispose();

    /// <summary>Queues an item, as a refresh would.</summary>
    /// <param name="item">The item.</param>
    internal void Enqueue(BaseItem item)
    {
        if (TranslationFetcher.FetchTarget(item) is { } target && _users.Wanted().Count > 0)
        {
            _queue.Writer.TryWrite(target.Id);
        }
    }

    private void OnRefreshCompleted(object? sender, GenericEventArgs<BaseItem> e) => Enqueue(e.Argument);

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        var id = e.Item.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                await _index.RemoveAsync(id, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not forget the translations of removed item {Item}", id);
            }
        });
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                await Task.Delay(Debounce, ct).ConfigureAwait(false);
                var ids = new HashSet<Guid>();
                while (_queue.Reader.TryRead(out var id))
                {
                    ids.Add(id);
                }

                var wanted = _users.Wanted();
                foreach (var id in ids)
                {
                    await FetchOneAsync(id, wanted, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task FetchOneAsync(Guid id, IReadOnlyList<string> wanted, CancellationToken ct)
    {
        if (_library.GetItemById(id) is not { } item)
        {
            return;
        }

        try
        {
            await _fetcher.FetchAsync(item, _fetcher.Missing(item, wanted, RefreshAge), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Could not fetch the translations of {Name} ({Item}): {Message}", item.Name, id, ex.Message);
        }
    }
}
