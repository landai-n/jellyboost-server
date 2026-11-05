using System.Collections.Concurrent;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>
/// In-memory view of the <c>StorageTier</c> table of <c>jellyboost.db</c>. Every question the upstream hooks ask is answered
/// from memory with hash lookups (item id, file id, exact path, season and series id) and one path-prefix test for the LTS
/// root, so asking never touches a disk and never scans the table.
/// </summary>
/// <remarks>
/// Rows handed out are copies: change a copy and write it back with <see cref="UpsertAsync"/> or
/// <see cref="TryTransitionAsync"/>, which update <c>jellyboost.db</c> and the memory indexes together. The state column is
/// the single source of truth for which path is served: see <see cref="StorageTier.IsServedFromLts"/>.
/// </remarks>
public sealed class ArchiveInventory : IArchiveInventory, IDisposable
{
    private readonly JellyboostDatabase _database;
    private readonly ArchiveOptions _options;
    private readonly ILogger<ArchiveInventory> _logger;
    private readonly string _ltsPrefix;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, Entry> _byFile = new();
    private readonly ConcurrentDictionary<Guid, Entry> _byItem = new();
    private readonly ConcurrentDictionary<string, PathRef> _byPath = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Entry>> _byFolder = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Entry>> _byDirectory = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, int> _archivedPerFolder = new();
    private readonly ConcurrentDictionary<Guid, byte> _moving = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveInventory"/> class.
    /// </summary>
    /// <param name="database">The Jellyboost database.</param>
    /// <param name="options">The archive options.</param>
    /// <param name="logger">The logger.</param>
    public ArchiveInventory(JellyboostDatabase database, ArchiveOptions options, ILogger<ArchiveInventory> logger)
    {
        _database = database;
        _options = options;
        _logger = logger;
        _ltsPrefix = options.Enabled
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.LtsRoot!)) + Path.DirectorySeparatorChar
            : string.Empty;
    }

    /// <inheritdoc />
    public bool IsEnabled => _options.Enabled;

    /// <summary>Gets the normalised LTS root, with a trailing separator; empty when the archive is off.</summary>
    public string LtsPrefix => _ltsPrefix;

    /// <summary>Gets the effective options.</summary>
    public ArchiveOptions Options => _options;

    /// <inheritdoc />
    public void Dispose() => _writeLock.Dispose();

    // ------------------------------------------------------------------ questions asked by the upstream hooks

    /// <inheritdoc />
    public bool IsArchivedPath(string? path)
        => IsEnabled && !string.IsNullOrEmpty(path) && path.StartsWith(_ltsPrefix, StringComparison.Ordinal);

    /// <inheritdoc />
    public bool IsArchivedItem(Guid itemId)
        => _byItem.TryGetValue(itemId, out var e) && e.Row.ServedFromLts;

    /// <inheritdoc />
    public bool HasArchivedFiles(Guid folderId)
        => _archivedPerFolder.TryGetValue(folderId, out var n) && n > 0;

    /// <inheritdoc />
    public string GetLibraryPath(Guid itemId, string path)
        => _byItem.TryGetValue(itemId, out var e) && e.Row.ServedFromLts ? e.Row.StsPath : path;

    /// <inheritdoc />
    public string ResolveServingPath(Guid mediaSourceId, string path)
        => _byItem.TryGetValue(mediaSourceId, out var e) ? (e.Row.ServedFromLts ? e.Row.LtsPath : e.Row.StsPath) : ResolveFilePath(path);

    /// <inheritdoc />
    public string ResolveFilePath(string path)
    {
        if (!_byPath.TryGetValue(path, out var r))
        {
            return path;
        }

        var served = r.Entry.Row.ServedFromLts;
        if (r.Sidecar < 0)
        {
            return served ? r.Entry.Row.LtsPath : r.Entry.Row.StsPath;
        }

        var sc = r.Entry.Sidecars[r.Sidecar];
        return served ? sc.Lts : sc.Sts;
    }

    /// <inheritdoc />
    public bool NotifyStsFileAppeared(Guid itemId, string stsPath)
    {
        if (!_byItem.TryGetValue(itemId, out var e) || e.Row.Tier != StorageTier.Lts || _moving.ContainsKey(e.Row.FileId))
        {
            // not archived, or the mover is working on it (its own swap must not look like a replacement)
            return false;
        }

        var row = e.Row.Clone();
        var oldLts = row.LtsPath;
        var sidecars = e.Sidecars;
        row.Tier = StorageTier.Sts;
        row.StsPath = stsPath;
        row.LtsPath = string.Empty;
        row.Sidecars = "[]";
        try
        {
            row.Bytes = new FileInfo(stsPath).Length;
        }
        catch (IOException)
        {
        }

        row.MovedAt = DateTime.UtcNow;
        _logger.LogInformation("{Path} was replaced on STS while archived; the LTS copy {Lts} is queued for deletion", stsPath, oldLts);

        // synchronous on purpose: the scan that calls this is already past the disk work for this folder
        var context = _database.CreateContext();
        using (context)
        {
            context.StorageTiers.Update(row);
            context.LtsDeleteRequests.Add(NewDelete(row.FileId, oldLts, "replaced", e.Row.Bytes));
            foreach (var sc in sidecars)
            {
                context.LtsDeleteRequests.Add(NewDelete(row.FileId, sc.Lts, "replaced", 0));
            }

            context.SaveChanges();
        }

        Index(row);
        return true;
    }

    // ------------------------------------------------------------------ queries for the mover

    /// <summary>Gets all rows (copies).</summary>
    /// <returns>The rows.</returns>
    public IReadOnlyList<StorageTier> All() => _byFile.Values.Select(e => e.Row.Clone()).ToArray();

    /// <summary>Gets a row by file id.</summary>
    /// <param name="fileId">The file id.</param>
    /// <returns>A copy of the row, or null.</returns>
    public StorageTier? GetByFile(Guid fileId) => _byFile.TryGetValue(fileId, out var e) ? e.Row.Clone() : null;

    /// <summary>Gets the row of the file an item (or media source) plays from.</summary>
    /// <param name="itemId">The item id.</param>
    /// <returns>A copy of the row, or null.</returns>
    public StorageTier? GetByItem(Guid itemId) => _byItem.TryGetValue(itemId, out var e) ? e.Row.Clone() : null;

    /// <summary>Gets the row that owns a path: the file or one of its sidecars, on STS or LTS.</summary>
    /// <param name="path">The path.</param>
    /// <returns>A copy of the row, or null.</returns>
    public StorageTier? GetByPath(string path) => _byPath.TryGetValue(path, out var r) ? r.Entry.Row.Clone() : null;

    /// <summary>Gets the rows whose STS file lives directly in a directory (a season folder, a movie folder).</summary>
    /// <param name="directory">The directory, as <see cref="Path.GetDirectoryName(string)"/> yields it for the STS path.</param>
    /// <returns>Copies of the rows.</returns>
    public IReadOnlyList<StorageTier> GetByStsDirectory(string directory)
        => _byDirectory.TryGetValue(directory, out var files) ? files.Values.Select(e => e.Row.Clone()).ToArray() : [];

    /// <summary>Gets the rows below a series.</summary>
    /// <param name="seriesId">The series id.</param>
    /// <returns>Copies of the rows.</returns>
    public IReadOnlyList<StorageTier> GetBySeries(Guid seriesId) => ByFolder(seriesId);

    /// <summary>Gets the rows of a season.</summary>
    /// <param name="seasonId">The season id.</param>
    /// <returns>Copies of the rows.</returns>
    public IReadOnlyList<StorageTier> GetBySeason(Guid seasonId) => ByFolder(seasonId);

    /// <summary>Gets the sidecars of a row.</summary>
    /// <param name="row">The row.</param>
    /// <returns>The sidecar path pairs.</returns>
    public IReadOnlyList<SidecarPair> GetSidecars(StorageTier row) => ParseSidecars(row.Sidecars);

    /// <summary>
    /// Marks a file as being moved, so that a file appearing at its STS path is not mistaken for a replacement. Dispose to end.
    /// </summary>
    /// <param name="fileId">The file id.</param>
    /// <returns>The scope, or null when a move of the file is already running.</returns>
    public IDisposable? TryBeginMove(Guid fileId)
        => _moving.TryAdd(fileId, 0) ? new MoveScope(_moving, fileId) : null;

    // ------------------------------------------------------------------ writes

    /// <summary>Loads the table into memory.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        await _database.EnsureMigratedAsync(cancellationToken).ConfigureAwait(false);
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var rows = await context.StorageTiers.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _byFile.Clear();
                _byItem.Clear();
                _byPath.Clear();
                _byFolder.Clear();
                _byDirectory.Clear();
                _archivedPerFolder.Clear();
                foreach (var row in rows)
                {
                    Index(row);
                }
            }
        }
    }

    /// <summary>Inserts or updates a row, in <c>jellyboost.db</c> and in memory.</summary>
    /// <param name="row">The row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task UpsertAsync(StorageTier row, CancellationToken cancellationToken)
    {
        ValidateState(row.Tier);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SaveAsync(row, cancellationToken).ConfigureAwait(false);
            Index(row.Clone());
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Changes the state of a file only if it still is in the expected state (compare and swap), updating the DB and the
    /// memory together. This is the one atomic step by which the serving path changes.
    /// </summary>
    /// <param name="fileId">The file id.</param>
    /// <param name="expected">The state the file must be in.</param>
    /// <param name="next">The new state.</param>
    /// <param name="mutate">Optional changes to the row (paths, bytes, timestamps) applied in the same step.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>False when the file is unknown or not in the expected state.</returns>
    public async Task<bool> TryTransitionAsync(Guid fileId, string expected, string next, Action<StorageTier>? mutate, CancellationToken cancellationToken)
    {
        ValidateState(next);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_byFile.TryGetValue(fileId, out var e) || e.Row.Tier != expected)
            {
                return false;
            }

            var row = e.Row.Clone();
            row.Tier = next;
            row.MovedAt = DateTime.UtcNow;
            mutate?.Invoke(row);
            row.Tier = next;
            await SaveAsync(row, cancellationToken).ConfigureAwait(false);
            Index(row);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Deletes a row (the file is back on STS and the inventory has no more to say about it).</summary>
    /// <param name="fileId">The file id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task RemoveAsync(Guid fileId, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                await context.StorageTiers.Where(r => r.FileId.Equals(fileId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            }

            Unindex(fileId);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Deletes the row of a file that is gone from STS, if <paramref name="isStale"/> still holds under the write lock and the
    /// mover is not working on the file. Only STS rows qualify. An LTS path an STS row still names (a leftover) is queued for
    /// deletion, never stat'ed; deletes already queued for the file stay, they are the cleanup of its drained LTS copy.
    /// </summary>
    /// <param name="fileId">The file id.</param>
    /// <param name="isStale">Decides, on the current row, whether it is stale (looks at STS only).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The row removed, or null when it was not (or no longer) removable.</returns>
    public async Task<StorageTier?> RemoveIfStaleAsync(Guid fileId, Func<StorageTier, bool> isStale, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_byFile.TryGetValue(fileId, out var e) || e.Row.Tier != StorageTier.Sts || _moving.ContainsKey(fileId) || !isStale(e.Row))
            {
                return null;
            }

            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                foreach (var lts in e.Sidecars.Select(s => s.Lts).Append(e.Row.LtsPath).Where(p => !string.IsNullOrEmpty(p)))
                {
                    context.LtsDeleteRequests.Add(NewDelete(fileId, lts, "stale", 0));
                }

                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await context.StorageTiers.Where(r => r.FileId.Equals(fileId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            }

            Unindex(fileId);
            return e.Row.Clone();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Updates the last access time of a file (in memory and in the DB).</summary>
    /// <param name="fileId">The file id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task TouchAsync(Guid fileId, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_byFile.TryGetValue(fileId, out var e))
            {
                var row = e.Row.Clone();
                row.LastAccess = DateTime.UtcNow;
                await SaveAsync(row, cancellationToken).ConfigureAwait(false);
                Index(row);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Changes fields of a row (jellyboost-grab snapshot, sizes) without changing its state, in the DB and in memory.</summary>
    /// <param name="fileId">The file id.</param>
    /// <param name="mutate">The change; the tier must not be changed here, use <see cref="TryTransitionAsync"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>False when the file is unknown.</returns>
    public async Task<bool> MutateAsync(Guid fileId, Action<StorageTier> mutate, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_byFile.TryGetValue(fileId, out var e))
            {
                return false;
            }

            var row = e.Row.Clone();
            var tier = row.Tier;
            mutate(row);
            row.Tier = tier;
            await SaveAsync(row, cancellationToken).ConfigureAwait(false);
            Index(row);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Records that a file on LTS must be deleted; the mover runs the deletes when the disk is awake.</summary>
    /// <param name="ltsPath">The LTS path.</param>
    /// <param name="reason">Why (<c>replaced</c>, <c>drained</c>...).</param>
    /// <param name="fileId">The file it came from.</param>
    /// <param name="bytes">Its size.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task QueueLtsDeleteAsync(string ltsPath, string reason, Guid? fileId, long bytes, CancellationToken cancellationToken)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            context.LtsDeleteRequests.Add(NewDelete(fileId, ltsPath, reason, bytes));
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Gets the pending LTS deletions, oldest first.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The requests.</returns>
    public async Task<IReadOnlyList<LtsDeleteRequest>> GetPendingLtsDeletesAsync(CancellationToken cancellationToken)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var list = await context.LtsDeleteRequests.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            return list.OrderBy(r => r.RequestedAt).ToArray();
        }
    }

    /// <summary>Removes a pending deletion once the mover has run it.</summary>
    /// <param name="id">The request id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task CompleteLtsDeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            await context.LtsDeleteRequests.Where(r => r.Id.Equals(id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ internals

    private static void ValidateState(string state)
    {
        if (Array.IndexOf(StorageTier.AllStates, state) < 0)
        {
            throw new ArgumentException("Unknown storage state " + state, nameof(state));
        }
    }

    private static LtsDeleteRequest NewDelete(Guid? fileId, string ltsPath, string reason, long bytes) => new()
    {
        Id = Guid.NewGuid(),
        FileId = fileId,
        LtsPath = ltsPath,
        Reason = reason,
        Bytes = bytes,
        RequestedAt = DateTime.UtcNow,
    };

    private static SidecarPair[] ParseSidecars(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]")
        {
            return [];
        }

        return JsonSerializer.Deserialize<SidecarPair[]>(json) ?? [];
    }

    private IReadOnlyList<StorageTier> ByFolder(Guid folderId)
        => _byFolder.TryGetValue(folderId, out var files) ? files.Values.Select(e => e.Row.Clone()).ToArray() : [];

    private async Task SaveAsync(StorageTier row, CancellationToken cancellationToken)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            if (await context.StorageTiers.AnyAsync(r => r.FileId.Equals(row.FileId), cancellationToken).ConfigureAwait(false))
            {
                context.StorageTiers.Update(row);
            }
            else
            {
                context.StorageTiers.Add(row);
            }

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void Index(StorageTier row)
    {
        lock (_gate)
        {
            Unindex(row.FileId);
            var entry = new Entry(row, ParseSidecars(row.Sidecars), JsonSerializer.Deserialize<Guid[]>(row.ItemIds) ?? []);
            _byFile[row.FileId] = entry;
            foreach (var id in entry.ItemIds)
            {
                _byItem[id] = entry;
            }

            AddPath(row.StsPath, entry, -1);
            AddPath(row.LtsPath, entry, -1);
            if (Path.GetDirectoryName(row.StsPath) is { Length: > 0 } dir)
            {
                _byDirectory.GetOrAdd(dir, _ => new())[row.FileId] = entry;
            }

            for (var i = 0; i < entry.Sidecars.Length; i++)
            {
                AddPath(entry.Sidecars[i].Sts, entry, i);
                AddPath(entry.Sidecars[i].Lts, entry, i);
            }

            foreach (var folder in new[] { row.SeriesId, row.SeasonId })
            {
                if (folder is { } f)
                {
                    _byFolder.GetOrAdd(f, _ => new()).TryAdd(row.FileId, entry);
                    _byFolder[f][row.FileId] = entry;
                    if (row.ServedFromLts)
                    {
                        _archivedPerFolder.AddOrUpdate(f, 1, (_, n) => n + 1);
                    }
                }
            }
        }
    }

    private void Unindex(Guid fileId)
    {
        lock (_gate)
        {
            if (!_byFile.TryRemove(fileId, out var old))
            {
                return;
            }

            foreach (var id in old.ItemIds)
            {
                if (_byItem.TryGetValue(id, out var cur) && ReferenceEquals(cur, old))
                {
                    _byItem.TryRemove(id, out _);
                }
            }

            foreach (var p in new[] { old.Row.StsPath, old.Row.LtsPath }.Concat(old.Sidecars.SelectMany(s => new[] { s.Sts, s.Lts })))
            {
                if (!string.IsNullOrEmpty(p) && _byPath.TryGetValue(p, out var r) && ReferenceEquals(r.Entry, old))
                {
                    _byPath.TryRemove(p, out _);
                }
            }

            if (Path.GetDirectoryName(old.Row.StsPath) is { Length: > 0 } oldDir && _byDirectory.TryGetValue(oldDir, out var inDir))
            {
                inDir.TryRemove(fileId, out _);
            }

            foreach (var folder in new[] { old.Row.SeriesId, old.Row.SeasonId })
            {
                if (folder is { } f)
                {
                    if (_byFolder.TryGetValue(f, out var files))
                    {
                        files.TryRemove(fileId, out _);
                    }

                    if (old.Row.ServedFromLts)
                    {
                        _archivedPerFolder.AddOrUpdate(f, 0, (_, n) => Math.Max(0, n - 1));
                    }
                }
            }
        }
    }

    private void AddPath(string path, Entry entry, int sidecar)
    {
        if (!string.IsNullOrEmpty(path))
        {
            _byPath[path] = new PathRef(entry, sidecar);
        }
    }

    /// <summary>A sidecar file (subtitle, nfo, thumbnail) and where it lives on each tier.</summary>
    /// <param name="Sts">The STS path.</param>
    /// <param name="Lts">The LTS path.</param>
    public sealed record SidecarPair(string Sts, string Lts);

    private sealed record Entry(StorageTier Row, SidecarPair[] Sidecars, Guid[] ItemIds);

    private readonly record struct PathRef(Entry Entry, int Sidecar);

    private sealed class MoveScope : IDisposable
    {
        private readonly ConcurrentDictionary<Guid, byte> _set;
        private readonly Guid _id;

        public MoveScope(ConcurrentDictionary<Guid, byte> set, Guid id)
        {
            _set = set;
            _id = id;
        }

        public void Dispose() => _set.TryRemove(_id, out _);
    }
}
