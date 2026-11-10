using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Trailers;

/// <summary>
/// Keeps preview trailers for each movie and series, one per language read in the household: queues an item when its metadata
/// arrives (the TMDB id comes with the first refresh, after the item is added), deletes its trailers when it leaves the library,
/// and downloads one trailer at a time. Which trailer suits which language is asked to TMDB (see <see cref="TrailerRanking"/>);
/// without it, the item's own list serves every language.
/// </summary>
public sealed class TrailerService : IHostedService, IDisposable
{
    private readonly ILibraryManager _library;
    private readonly TrailerStore _store;
    private readonly TrailerFetcher _fetcher;
    private readonly TrailerLanguages _languages;
    private readonly ITrailerVideoSource _videos;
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
    /// <param name="languages">The household's languages.</param>
    /// <param name="videos">TMDB's videos.</param>
    /// <param name="logger">The logger.</param>
    public TrailerService(ILibraryManager library, TrailerStore store, TrailerFetcher fetcher, TrailerLanguages languages, ITrailerVideoSource videos, ILogger<TrailerService> logger)
    {
        _library = library;
        _store = store;
        _fetcher = fetcher;
        _languages = languages;
        _videos = videos;
        _logger = logger;
    }

    /// <summary>Gets or sets the pause between two downloads, to stay a modest client of YouTube.</summary>
    public TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets how many of a language's trailers are tried, in order, until one is stored.</summary>
    public static int MaxTries => TrailerStore.MaxTries;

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

        if (!Needs(item, DateTime.UtcNow))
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
        if (!Previewed(item) || !_store.Settings.Enabled || !Needs(item, DateTime.UtcNow))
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

    /// <summary>
    /// Whether an item needs work: its choices are missing or old (or a language was picked since), or a household language has
    /// no stored trailer and one of its first <see cref="MaxTries"/> may be tried.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="now">Now.</param>
    /// <returns>Whether.</returns>
    public bool Needs(BaseItem item, DateTime now)
    {
        var tmdb = TmdbOf(item) is not null;
        var remote = YouTube.VideoIds(item.RemoteTrailers);
        if (_store.Read(item.Id) is not { } index)
        {
            return tmdb || remote.Count > 0;
        }

        var languages = _languages.Household(item);
        return ChoicesDue(index, languages, tmdb, remote, now) || languages.Any(l => _store.LanguageNeeds(item.Id, index, l, now));
    }

    private static bool ChoicesDue(TrailerIndex index, IReadOnlyCollection<string> languages, bool tmdb, IReadOnlyList<string> remote, DateTime now)
    {
        if (index.Source == TrailerIndex.FromTmdb)
        {
            return now - index.ChosenAt >= TrailerStore.ChoicesLifetime || languages.Any(l => !index.Choices.ContainsKey(l));
        }

        // the item's own list: until TMDB answers, or as long as the item has no TMDB id (its list may change)
        return (tmdb && now - index.ChosenAt >= TrailerStore.FallbackLifetime)
            || !index.CandidatesFor(string.Empty).SequenceEqual(remote, StringComparer.Ordinal);
    }

    private static (string Kind, int Id)? TmdbOf(BaseItem item)
    {
        var kind = item is Series ? "tv" : "movie";
        return item.TryGetProviderId(MetadataProvider.Tmdb, out var raw) && int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? (kind, id)
            : null;
    }

    private async Task<TrailerIndex> ChooseAsync(BaseItem item, IReadOnlyCollection<string> languages, IReadOnlyList<string> remote, TrailerIndex index, CancellationToken cancellationToken)
    {
        if (TmdbOf(item) is { } tmdb)
        {
            try
            {
                var asked = languages.Append("en").Distinct(StringComparer.Ordinal).ToList();
                if (await _videos.GetAsync(tmdb.Kind, tmdb.Id, asked, cancellationToken).ConfigureAwait(false) is { } videos)
                {
                    // a language TMDB has no trailer or teaser for at all: the item's own list
                    var choices = asked.ToDictionary(l => l, l => TrailerRanking.Rank(videos, l) is { Length: > 0 } ranked ? ranked : remote.ToArray(), StringComparer.Ordinal);
                    var names = videos.Where(v => !string.IsNullOrWhiteSpace(v.Name)).DistinctBy(v => v.Key).ToDictionary(v => v.Key, v => v.Name!, StringComparer.Ordinal);
                    index = index with { Source = TrailerIndex.FromTmdb, ChosenAt = DateTime.UtcNow, Choices = choices, Names = names };
                    _store.Write(item.Id, index);
                    return index;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("TMDB videos of {Item} unavailable, using its own trailers: {Message}", item.Id, ex.Message);
            }
        }

        index = index with
        {
            Source = TrailerIndex.FromItem,
            ChosenAt = DateTime.UtcNow,
            Choices = new Dictionary<string, string[]>(StringComparer.Ordinal) { [string.Empty] = remote.ToArray() },
            Names = new Dictionary<string, string>(),
        };
        _store.Write(item.Id, index);
        return index;
    }

    private async Task ProcessAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            // read again: the item may have left, changed trailer, or been fetched while it waited
            if (!_store.Settings.Enabled || _library.GetItemById(id) is not { } item || !Needs(item, DateTime.UtcNow))
            {
                return;
            }

            var languages = _languages.Household(item);
            var remote = YouTube.VideoIds(item.RemoteTrailers);
            var index = _store.Read(id) ?? TrailerIndex.Empty;
            if (ChoicesDue(index, languages, TmdbOf(item) is not null, remote, DateTime.UtcNow))
            {
                index = await ChooseAsync(item, languages, remote, index, cancellationToken).ConfigureAwait(false);
            }

            foreach (var language in languages)
            {
                index = _store.Read(id) ?? index;
                // a removed or blocked video: the language's next trailer
                foreach (var video in _store.ToFetch(id, index, language, DateTime.UtcNow))
                {
                    var stored = await _fetcher.FetchAsync(id, video, cancellationToken).ConfigureAwait(false);
                    await Task.Delay(Pause, cancellationToken).ConfigureAwait(false);
                    if (stored)
                    {
                        break;
                    }
                }
            }

            // only the files a language plays now
            index = _store.Read(id) ?? index;
            var keep = languages.Select(l => _store.Current(id, index, l) ?? _store.FirstStored(id, index.CandidatesFor(l))).OfType<string>()
                .Select(p => Path.GetFileNameWithoutExtension(p).Split('.')[1]);
            _store.Prune(id, keep);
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
