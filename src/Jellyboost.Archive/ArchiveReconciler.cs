using System.Collections.Concurrent;
using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>Something an administrator should look at, kept for the status overview.</summary>
/// <param name="Kind">Short code, for instance <c>upgrade-while-archived</c>.</param>
/// <param name="FileId">The inventory file the warning is about.</param>
/// <param name="Path">The path that caused it.</param>
/// <param name="Message">What happened and what was (not) done.</param>
/// <param name="At">When it was first noticed (UTC).</param>
public sealed record ArchiveWarning(string Kind, Guid FileId, string Path, string Message, DateTime At);

/// <summary>
/// Keeps the inventory in step with an arr that upgrades files: the new file has a new name, so Jellyfin sees a new item and
/// drops the old one, and the row of the old file would stay behind. Rows are only judged when they are in tier STS (the file
/// is supposed to be on the library disk) and only by looking at STS, memory and the database: the archive disk is never
/// touched. Nothing is removed while the STS library root is missing or empty (an unmounted disk), while the mover works on
/// the file, or while a row is in any other state.
/// </summary>
public sealed class ArchiveReconciler : IHostedService
{
    private const int MaxRemovalsPerPass = 200;
    private const int MaxWarnings = 50;
    private const int MaxRemembered = 1000;
    private static readonly TimeSpan Memory = TimeSpan.FromHours(1);

    private readonly ILibraryManager _libraryManager;
    private readonly ArchiveInventory _inventory;
    private readonly ArchiveJobStore _store;
    private readonly ArchiveOptions _options;
    private readonly ILogger<ArchiveReconciler> _logger;
    private readonly object _warningsGate = new();
    private readonly List<ArchiveWarning> _warnings = new();
    private readonly ConcurrentDictionary<Guid, Gone> _removed = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, DateTime>> _added = new(StringComparer.Ordinal);
    private DateTime _lastPass = DateTime.MinValue;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveReconciler"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="inventory">The inventory.</param>
    /// <param name="store">The job store.</param>
    /// <param name="options">The options.</param>
    /// <param name="logger">The logger.</param>
    public ArchiveReconciler(ILibraryManager libraryManager, ArchiveInventory inventory, ArchiveJobStore store, ArchiveOptions options, ILogger<ArchiveReconciler> logger)
    {
        _libraryManager = libraryManager;
        _inventory = inventory;
        _store = store;
        _options = options;
        _logger = logger;
    }

    /// <summary>Gets the warnings raised so far, oldest first.</summary>
    public IReadOnlyList<ArchiveWarning> Warnings
    {
        get
        {
            lock (_warningsGate)
            {
                // a warning ends with its cause: the title was restored (or its row is gone)
                _warnings.RemoveAll(w => _inventory.GetByFile(w.FileId) is not { ServedFromLts: true });
                return _warnings.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_inventory.IsEnabled)
        {
            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemRemoved += OnItemRemoved;
            _libraryManager.ItemUpdated += OnItemUpdated;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        _libraryManager.ItemRemoved -= OnItemRemoved;
        _libraryManager.ItemUpdated -= OnItemUpdated;
        return Task.CompletedTask;
    }

    /// <summary>Handles a removed item (also called by tests): drops the STS rows it leaves behind.</summary>
    /// <param name="item">The removed item.</param>
    /// <returns>A task.</returns>
    public async Task HandleItemRemovedAsync(BaseItem item)
    {
        try
        {
            foreach (var row in RowsOf(item))
            {
                var dir = Path.GetDirectoryName(row.StsPath) ?? string.Empty;
                var key = item is Video ? KeyOf(item, dir) : null;
                if (await RemoveAsync(row.FileId, item.Id, CancellationToken.None).ConfigureAwait(false) is { } removed && key is not null && new[] { removed.LastAccess, removed.MovedAt }.Max() is { } access)
                {
                    if (_removed.Count >= MaxRemembered)
                    {
                        _removed.Clear(); // only an optimisation for the time between two scans
                    }

                    _removed[removed.FileId] = new Gone(dir, key, access, DateTime.UtcNow);
                    await MatchAsync(dir).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Reconciling the archive inventory after the removal of {Item} failed", item.Id);
        }
    }

    /// <summary>Handles an added item (also called by tests): remembers it for the carry-over and the archived-title check.</summary>
    /// <param name="item">The added item.</param>
    /// <returns>A task.</returns>
    public async Task HandleItemAddedAsync(BaseItem item)
    {
        try
        {
            if (item is not Video || !item.IsFileProtocol || string.IsNullOrEmpty(item.Path) || _inventory.IsArchivedPath(item.Path) || item.IsVirtualItem
                || _inventory.GetByItem(item.Id) is not null || _inventory.GetByPath(item.Path) is not null)
            {
                return;
            }

            var dir = Path.GetDirectoryName(item.Path) ?? string.Empty;
            if (_added.Count >= MaxRemembered)
            {
                _added.Clear();
            }

            _added.GetOrAdd(dir, _ => new())[item.Id] = DateTime.UtcNow;
            await MatchAsync(dir).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Reconciling the archive inventory after the addition of {Item} failed", item.Id);
        }
    }

    /// <summary>Runs <see cref="ReconcileAsync"/> when <see cref="ArchiveOptions.ReconcileInterval"/> has passed since the last time.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task RunIfDueAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - _lastPass < _options.ReconcileInterval)
        {
            return;
        }

        _lastPass = DateTime.UtcNow;
        await ReconcileAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The safety net: removes STS rows whose file is gone from the library disk and whose items are gone from the library, at
    /// most 200 per pass, and re-checks the archived titles for a new file next to the archived one.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows removed.</returns>
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        if (!_inventory.IsEnabled)
        {
            return 0;
        }

        var removed = 0;
        var roots = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var row in _inventory.All().Where(r => r.Tier == StorageTier.Sts))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (removed >= MaxRemovalsPerPass)
            {
                _logger.LogInformation("Archive inventory reconcile stopped at {Max} removals; the rest follows in the next pass", MaxRemovalsPerPass);
                break;
            }

            if (File.Exists(row.StsPath) || !RootAvailable(row.StsPath, roots))
            {
                continue;
            }

            if (await RemoveAsync(row.FileId, null, cancellationToken).ConfigureAwait(false) is not null)
            {
                removed++;
            }
        }

        if (removed > 0)
        {
            _logger.LogInformation("Archive inventory reconcile removed {Count} stale row(s)", removed);
        }

        ScanForUpgradesOfArchivedTitles();
        return removed;
    }

    // "the same title" for an upgrade: the same folder and, for episodes, the same numbers. A movie sitting loose in a library root
    // shares its folder with every other movie there, so it has no key.
    private string? KeyOf(BaseItem item, string dir)
        => item switch
        {
            Episode e => $"{dir}|e{e.ParentIndexNumber}x{e.IndexNumber}-{e.IndexNumberEnd}",
            Movie when !IsLibraryRoot(dir) => $"{dir}|m",
            _ => null,
        };

    private bool IsLibraryRoot(string dir)
        => _libraryManager.GetVirtualFolders().SelectMany(f => f.Locations ?? []).Any(l => string.Equals(Path.TrimEndingDirectorySeparator(l), dir, StringComparison.Ordinal));

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is Video)
        {
            _ = Task.Run(() => HandleItemAddedAsync(e.Item));
        }
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        // the numbers of a new episode arrive with its first refresh
        if (e.Item is Episode && !string.IsNullOrEmpty(e.Item.Path) && Path.GetDirectoryName(e.Item.Path) is { } dir && _added.ContainsKey(dir))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await MatchAsync(dir).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Reconciling the archive inventory after an update in {Directory} failed", dir);
                }
            });
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is Video or Series or Season)
        {
            _ = Task.Run(() => HandleItemRemovedAsync(e.Item));
        }
    }

    // the rows an item removal may have orphaned (STS tier only: LTS rows keep their items, the scan skips them)
    private IEnumerable<StorageTier> RowsOf(BaseItem item)
        => (item switch
        {
            Series s => _inventory.GetBySeries(s.Id),
            Season s => _inventory.GetBySeason(s.Id),
            _ => _inventory.GetByItem(item.Id) is { } r ? [r] : [],
        }).Where(r => r.Tier == StorageTier.Sts);

    private async Task<StorageTier?> RemoveAsync(Guid fileId, Guid? removedItem, CancellationToken ct)
    {
        var roots = new Dictionary<string, bool>(StringComparer.Ordinal);
        var removed = await _inventory.RemoveIfStaleAsync(
            fileId,
            row => !_inventory.IsArchivedPath(row.StsPath)
                && RootAvailable(row.StsPath, roots)
                && !File.Exists(row.StsPath)
                && JsonItemIds(row).All(id => id == removedItem || _libraryManager.GetItemById(id) is null),
            ct).ConfigureAwait(false);
        if (removed is null)
        {
            return null;
        }

        _logger.LogInformation("{Path} is gone from STS and its item with it (an upgrade by the arr?); the stale inventory row {File} was removed", removed.StsPath, removed.FileId);

        // a queued archive of the dead file would only fail
        var ids = JsonItemIds(removed).ToHashSet();
        await _store.CancelWhereAsync(j => j.FileId == removed.FileId || ids.Contains(j.ItemId), "The file is gone from the library", ct).ConfigureAwait(false);
        return removed;
    }

    // New files of a directory against what is known there: a removed file of the same title (access time moves over) and an
    // archived file of the same title (warning). Episodes get their numbers only after the scan has refreshed them, so the
    // new item is read again every time instead of being keyed once when it was added.
    private async Task MatchAsync(string dir)
    {
        if (!_added.TryGetValue(dir, out var pending))
        {
            return;
        }

        var archived = _inventory.GetByStsDirectory(dir).Where(r => r.ServedFromLts).ToList();
        foreach (var (itemId, at) in pending.ToArray())
        {
            if (DateTime.UtcNow - at > Memory)
            {
                pending.TryRemove(itemId, out _);
                continue;
            }

            if (_libraryManager.GetItemById(itemId) is not Video item || string.IsNullOrEmpty(item.Path) || KeyOf(item, dir) is not { } key || key.EndsWith("ex-", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var row in archived.Where(r => SameTitle(r, key, dir)))
            {
                Warn(row, item.Path);
            }

            var gone = _removed.FirstOrDefault(r => r.Value.Dir == dir && r.Value.Key == key && DateTime.UtcNow - r.Value.At < Memory);
            if (gone.Value is not null && _removed.TryRemove(gone.Key, out _))
            {
                pending.TryRemove(itemId, out _);
                await ApplyCarryAsync(itemId, gone.Value.Access).ConfigureAwait(false);
            }
        }
    }

    // What an upgrade loses is the policy's hysteresis after a restore (restored or read recently = not a candidate): the policy
    // keeps it in the row, the new file has none. Everything else (played state, favorites) Jellyfin keeps by provider id and
    // series/episode index, and the arr snapshot of the old file is deliberately not carried over.
    private async Task ApplyCarryAsync(Guid itemId, DateTime access)
    {
        if (_libraryManager.GetItemById(itemId) is not Video item || _inventory.GetByItem(itemId) is not null || string.IsNullOrEmpty(item.Path) || _inventory.IsArchivedPath(item.Path))
        {
            return;
        }

        var episode = item as Episode;
        await _inventory.UpsertAsync(
            new StorageTier
            {
                FileId = item.Id,
                ItemIds = System.Text.Json.JsonSerializer.Serialize(new[] { item.Id }),
                SeriesId = episode is { SeriesId: var series } && series != Guid.Empty ? series : null,
                SeasonId = episode is { SeasonId: var season } && season != Guid.Empty ? season : null,
                Tier = StorageTier.Sts,
                StsPath = item.Path,
                Bytes = item.Size ?? 0,
                LastAccess = access,
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    private bool RootAvailable(string path, Dictionary<string, bool> cache)
    {
        var root = _libraryManager.GetVirtualFolders()
            .SelectMany(f => f.Locations ?? [])
            .Select(l => Path.TrimEndingDirectorySeparator(l) + Path.DirectorySeparatorChar)
            .Where(l => path.StartsWith(l, StringComparison.Ordinal))
            .OrderByDescending(l => l.Length)
            .FirstOrDefault();
        if (root is null)
        {
            return false; // not (or no longer) in any library: the row cannot be judged
        }

        if (!cache.TryGetValue(root, out var available))
        {
            try
            {
                // an unmounted disk usually leaves an empty mount point behind: an empty root is not evidence of anything
                available = Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                available = false;
            }

            cache[root] = available;
        }

        return available;
    }

    private bool SameTitle(StorageTier row, string key, string dir)
        => JsonItemIds(row).Select(id => _libraryManager.GetItemById(id)).OfType<Video>().Any(i => KeyOf(i, dir) == key);

    // one library query, only while something is archived: finds new files next to archived ones that no event reported
    private void ScanForUpgradesOfArchivedTitles()
    {
        var archived = _inventory.All().Where(r => r.ServedFromLts).ToList();
        if (archived.Count == 0)
        {
            return;
        }

        var dirs = archived.Select(r => Path.GetDirectoryName(r.StsPath) ?? string.Empty).ToHashSet(StringComparer.Ordinal);
        foreach (var item in _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode], IsVirtualItem = false, Recursive = true, DtoOptions = new DtoOptions(false) }))
        {
            if (string.IsNullOrEmpty(item.Path) || _inventory.IsArchivedPath(item.Path) || _inventory.GetByItem(item.Id) is not null || Path.GetDirectoryName(item.Path) is not { } dir || !dirs.Contains(dir) || _inventory.GetByPath(item.Path) is not null)
            {
                continue;
            }

            var key = KeyOf(item, dir);
            foreach (var row in archived.Where(r => Path.GetDirectoryName(r.StsPath) == dir))
            {
                if (key is not null && SameTitle(row, key, dir))
                {
                    Warn(row, item.Path);
                }
            }
        }
    }

    private void Warn(StorageTier row, string newPath)
    {
        var message = $"{Path.GetFileName(newPath)} appeared next to the archived {Path.GetFileName(row.StsPath)} for the same title (an arr upgrade while archived?). Nothing was deleted: restore the title to choose which file to keep.";
        lock (_warningsGate)
        {
            if (_warnings.Any(w => w.Path == newPath && w.FileId == row.FileId))
            {
                return;
            }

            _warnings.Add(new ArchiveWarning("upgrade-while-archived", row.FileId, newPath, message, DateTime.UtcNow));
            if (_warnings.Count > MaxWarnings)
            {
                _warnings.RemoveAt(0);
            }
        }

        _logger.LogWarning("{Message}", message);
    }

    private sealed record Gone(string Dir, string Key, DateTime Access, DateTime At);

    private static IEnumerable<Guid> JsonItemIds(StorageTier row)
        => System.Text.Json.JsonSerializer.Deserialize<Guid[]>(row.ItemIds) ?? [];
}
