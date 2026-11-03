using System.Collections.Concurrent;
using Jellyboost.Abstractions;
using Jellyboost.Data.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>
/// Reacts to what users do: playback start and stop, favorites, and opening the details of an item. Handlers return at
/// once (they run inside requests); the work runs in the background. The user interest rules are those of the plan's
/// "Playback while a file is moving" table.
/// </summary>
public sealed class ArchiveTriggers : IHostedService, IArchiveActivity
{
    private readonly ISessionManager _sessions;
    private readonly IUserDataManager _userData;
    private readonly IUserManager _users;
    private readonly ILibraryManager _libraryManager;
    private readonly ArchiveInventory _inventory;
    private readonly ArchiveJobStore _store;
    private readonly ArchiveRequestPlanner _planner;
    private readonly FileReaderRegistry _readers;
    private readonly ArchiveOptions _options;
    private readonly ILogger<ArchiveTriggers> _logger;
    private readonly ConcurrentDictionary<Guid, int> _playing = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _prewarmed = new();
    private readonly ConcurrentQueue<string> _prewarmLog = new();
    private int _prewarmRunning;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveTriggers"/> class.
    /// </summary>
    /// <param name="sessions">The session manager.</param>
    /// <param name="userData">The user data manager.</param>
    /// <param name="users">The user manager.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="inventory">The inventory.</param>
    /// <param name="store">The job store.</param>
    /// <param name="planner">The planner.</param>
    /// <param name="readers">The reader registry.</param>
    /// <param name="options">The options.</param>
    /// <param name="logger">The logger.</param>
    public ArchiveTriggers(
        ISessionManager sessions,
        IUserDataManager userData,
        IUserManager users,
        ILibraryManager libraryManager,
        ArchiveInventory inventory,
        ArchiveJobStore store,
        ArchiveRequestPlanner planner,
        FileReaderRegistry readers,
        ArchiveOptions options,
        ILogger<ArchiveTriggers> logger)
    {
        _sessions = sessions;
        _userData = userData;
        _users = users;
        _libraryManager = libraryManager;
        _inventory = inventory;
        _store = store;
        _planner = planner;
        _readers = readers;
        _options = options;
        _logger = logger;
    }

    /// <summary>Gets the paths read by prewarms, oldest first (for the admin overview and tests).</summary>
    public IReadOnlyList<string> Prewarmed => _prewarmLog.ToArray();

    /// <summary>Gets the files being played right now (by file id).</summary>
    public IReadOnlyCollection<Guid> Playing => _playing.Keys.ToArray();

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_inventory.IsEnabled)
        {
            return Task.CompletedTask;
        }

        _sessions.PlaybackStart += OnPlaybackStart;
        _sessions.PlaybackStopped += OnPlaybackStopped;
        _userData.UserDataSaved += OnUserDataSaved;
        ArchiveGate.Activity = this;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart -= OnPlaybackStart;
        _sessions.PlaybackStopped -= OnPlaybackStopped;
        _userData.UserDataSaved -= OnUserDataSaved;
        if (ReferenceEquals(ArchiveGate.Activity, this))
        {
            ArchiveGate.Activity = null;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void OnItemDetails(Guid itemId, Guid userId) => _ = Task.Run(() => PrewarmAsync(itemId, userId));

    /// <summary>Handles the start of playback of an item: policy cancellation, last access, season prefetch.</summary>
    /// <param name="item">The item.</param>
    /// <returns>A task.</returns>
    public async Task HandlePlaybackStartAsync(BaseItem item)
    {
        try
        {
            var fileId = FileIdOf(item);
            if (_inventory.GetByFile(fileId) is not null)
            {
                await _inventory.TouchAsync(fileId, CancellationToken.None).ConfigureAwait(false);
            }

            // user interest wins over a policy archive: this file and the rest of its season or movie stay on STS
            var group = GroupOf(item);
            var cancelled = await _store.CancelWhereAsync(
                j => j.Kind == ArchiveJob.KindArchive && j.Origin == ArchiveJob.OriginPolicy && (j.FileId == fileId || (group is not null && j.GroupId == group)),
                "A user started playing it; the policy archive was cancelled").ConfigureAwait(false);
            if (cancelled > 0)
            {
                _logger.LogInformation("Playback of {Item} cancelled {Count} policy archive job(s)", item.Name, cancelled);
            }

            if (item is Episode episode && _inventory.GetByFile(fileId) is { ServedFromLts: true })
            {
                await PrefetchSeasonAsync(episode).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Playback start handling failed");
        }
    }

    /// <summary>Handles the end of playback: resumes the prefetch job that was waiting for this file.</summary>
    /// <param name="item">The item.</param>
    /// <returns>A task.</returns>
    public async Task HandlePlaybackStoppedAsync(BaseItem item)
    {
        try
        {
            var fileId = FileIdOf(item);
            if (_inventory.GetByFile(fileId) is not null)
            {
                await _inventory.TouchAsync(fileId, CancellationToken.None).ConfigureAwait(false);
            }

            if (!_playing.ContainsKey(fileId))
            {
                await _store.ResumePausedAsync(fileId).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Playback stop handling failed");
        }
    }

    /// <summary>Handles a favorite being set: cancels archiving of the item's files and restores the archived ones at top priority.</summary>
    /// <param name="item">The favorited item (movie, episode, season or series).</param>
    /// <param name="userId">The user.</param>
    /// <returns>A task.</returns>
    public async Task HandleFavoriteAsync(BaseItem item, Guid userId)
    {
        try
        {
            if (!ArchiveRequestPlanner.IsSupported(item))
            {
                return;
            }

            var files = _planner.Expand(item);
            var ids = files.Select(f => f.FileId).ToHashSet();
            var cancelled = await _store.CancelWhereAsync(j => j.Kind == ArchiveJob.KindArchive && ids.Contains(j.FileId), "Favorited while archiving; it stays on STS").ConfigureAwait(false);
            if (cancelled > 0)
            {
                _logger.LogInformation("Favorite on {Item} cancelled {Count} archive job(s)", item.Name, cancelled);
            }

            await _planner.EnqueueFilesAsync(files, ArchiveJob.KindRestore, ArchiveJob.OriginFavorite, userId, null, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Favorite handling failed");
        }
    }

    /// <summary>Queues the restore of the rest of an episode's season in play order; the episode being streamed waits until it stops.</summary>
    /// <param name="episode">The episode that started playing.</param>
    /// <returns>A task.</returns>
    public async Task PrefetchSeasonAsync(Episode episode)
    {
        var files = _planner.ExpandSeasonFrom(episode).Where(f => _inventory.GetByFile(f.FileId) is { Tier: StorageTier.Lts }).ToList();
        if (files.Count == 0)
        {
            return;
        }

        var paused = files.Where(f => _playing.ContainsKey(f.FileId)).Select(f => f.FileId).ToHashSet();
        await _planner.EnqueueFilesAsync(files, ArchiveJob.KindRestore, ArchiveJob.OriginPrefetch, null, null, paused, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Reads the first bytes of the file an item details page is likely to play, so the archive disk spins up.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="userId">The user.</param>
    /// <returns>A task.</returns>
    public async Task PrewarmAsync(Guid itemId, Guid userId)
    {
        try
        {
            if (_options.PrewarmBytes <= 0)
            {
                return;
            }

            var item = _libraryManager.GetItemById(itemId);
            var target = item is null ? null : NextTarget(item, userId);
            if (target is null)
            {
                return;
            }

            var fileId = FileIdOf(target);
            var row = _inventory.GetByFile(fileId);
            if (row is null || !row.ServedFromLts)
            {
                return; // on STS: nothing to wake
            }

            var now = DateTime.UtcNow;
            if (_prewarmed.TryGetValue(fileId, out var last) && now - last < _options.PrewarmDebounce)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _prewarmRunning, 1, 0) != 0)
            {
                return; // one prewarm at a time per disk (there is one archive disk)
            }

            try
            {
                _prewarmed[fileId] = now;
                _readers.NoteLtsActivity();
                var buffer = new byte[64 * 1024];
                long read = 0;
                await using (var stream = new FileStream(row.LtsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    while (read < _options.PrewarmBytes)
                    {
                        var n = await stream.ReadAsync(buffer).ConfigureAwait(false);
                        if (n == 0)
                        {
                            break;
                        }

                        read += n;
                    }
                }

                _prewarmLog.Enqueue(row.LtsPath);
                while (_prewarmLog.Count > 200)
                {
                    _prewarmLog.TryDequeue(out _);
                }

                await _inventory.TouchAsync(fileId, CancellationToken.None).ConfigureAwait(false);
                _readers.NoteLtsActivity();
            }
            finally
            {
                Interlocked.Exchange(ref _prewarmRunning, 0);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Prewarm of {Item} failed", itemId);
        }
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Item is not { } item)
        {
            return;
        }

        _playing.AddOrUpdate(FileIdOf(item), 1, (_, n) => n + 1);
        _ = Task.Run(() => HandlePlaybackStartAsync(item));
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Item is not { } item)
        {
            return;
        }

        var fileId = FileIdOf(item);
        if (_playing.AddOrUpdate(fileId, 0, (_, n) => Math.Max(0, n - 1)) == 0)
        {
            _playing.TryRemove(new KeyValuePair<Guid, int>(fileId, 0));
        }

        _ = Task.Run(() => HandlePlaybackStoppedAsync(item));
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        // Import: the Archiverr migration copies a favorite onto an item that is archived on purpose; that must not restore it
        if (e.SaveReason is UserDataSaveReason.PlaybackStart or UserDataSaveReason.PlaybackProgress or UserDataSaveReason.PlaybackFinished
            or UserDataSaveReason.Import
            || e.UserData is not { IsFavorite: true } || e.Item is not { } item)
        {
            return;
        }

        var userId = e.UserId;
        _ = Task.Run(() => HandleFavoriteAsync(item, userId));
    }

    private Guid FileIdOf(BaseItem item) => _inventory.GetByItem(item.Id)?.FileId ?? item.Id;

    private Guid? GroupOf(BaseItem item) => item switch
    {
        Episode e when e.SeasonId != Guid.Empty => e.SeasonId,
        Video v => _planner.PrimaryOf(v).Id,
        _ => null,
    };

    private BaseItem? NextTarget(BaseItem item, Guid userId)
    {
        if (item is Video)
        {
            return item;
        }

        if (item is not (Season or Series))
        {
            return null;
        }

        var user = _users.GetUserById(userId);
        var episodes = _planner.Expand(item).Select(f => _libraryManager.GetItemById(f.ItemId)).OfType<Episode>().ToList();
        if (episodes.Count == 0)
        {
            return null;
        }

        if (user is null)
        {
            return episodes[0];
        }

        // the next unplayed episode for this user; specials only when there is nothing else
        var regular = episodes.Where(e => e.ParentIndexNumber != 0).ToList();
        var pool = regular.Count > 0 ? regular : episodes;
        return pool.FirstOrDefault(e => _userData.GetUserData(user, e)?.Played != true) ?? pool[0];
    }
}
