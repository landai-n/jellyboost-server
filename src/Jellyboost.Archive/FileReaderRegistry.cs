using Jellyboost.Abstractions;
using Jellyboost.Data.Entities;

namespace Jellyboost.Archive;

/// <summary>
/// Counts the readers of media files. A reader is registered under the path it opened (the serving path at the time), so
/// a file being read from the old copy keeps that copy alive while new readers, resolved to the new copy, do not.
/// </summary>
public sealed class FileReaderRegistry : IFileReaderRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<Lease>> _byPath = new(StringComparer.Ordinal);
    private readonly ArchiveOptions _options;
    private readonly string _ltsPrefix;
    private long _lastLtsActivityTicks;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileReaderRegistry"/> class.
    /// </summary>
    /// <param name="options">The archive options.</param>
    public FileReaderRegistry(ArchiveOptions options)
    {
        _options = options;
        _ltsPrefix = options.Enabled ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.LtsRoot!)) + Path.DirectorySeparatorChar : string.Empty;
    }

    /// <summary>Raised when a reader ended (the mover may now drain or start a waiting job).</summary>
    public event Action? ReaderEnded;

    /// <summary>Gets the time LTS was last read by a reader, prewarm or the mover (UTC); null if never.</summary>
    public DateTime? LastLtsActivity
    {
        get
        {
            var t = Interlocked.Read(ref _lastLtsActivityTicks);
            return t == 0 ? null : new DateTime(t, DateTimeKind.Utc);
        }
    }

    /// <summary>Records that LTS did IO now (a prewarm, the mover's own copy).</summary>
    public void NoteLtsActivity() => Interlocked.Exchange(ref _lastLtsActivityTicks, DateTime.UtcNow.Ticks);

    /// <inheritdoc />
    public IDisposable Acquire(string path, ArchiveReaderKind kind, TimeSpan? lease = null)
    {
        var l = new Lease(this, path, kind, DateTime.UtcNow, lease is { } t ? DateTime.UtcNow + t : null);
        lock (_gate)
        {
            if (!_byPath.TryGetValue(path, out var list))
            {
                _byPath[path] = list = new List<Lease>();
            }

            list.Add(l);
        }

        if (IsLts(path))
        {
            NoteLtsActivity();
        }

        return l;
    }

    /// <summary>Gets the number of live readers of exactly this path.</summary>
    /// <param name="path">The path.</param>
    /// <returns>The count.</returns>
    public int Count(string path)
    {
        lock (_gate)
        {
            return _byPath.TryGetValue(path, out var list) ? Live(list, path) : 0;
        }
    }

    /// <summary>Gets the number of live readers of any of the paths.</summary>
    /// <param name="paths">The paths.</param>
    /// <returns>The count.</returns>
    public int Count(IEnumerable<string> paths)
    {
        lock (_gate)
        {
            var n = 0;
            foreach (var path in paths)
            {
                if (!string.IsNullOrEmpty(path) && _byPath.TryGetValue(path, out var list))
                {
                    n += Live(list, path);
                }
            }

            return n;
        }
    }

    /// <summary>Gets the readers of the files of a row on its STS side.</summary>
    /// <param name="row">The row.</param>
    /// <param name="sidecars">Its sidecars.</param>
    /// <param name="lts">True for the LTS copy, false for the STS copy.</param>
    /// <returns>The count.</returns>
    public int CountForFile(StorageTier row, IEnumerable<ArchiveInventory.SidecarPair> sidecars, bool lts)
        => Count(sidecars.Select(s => lts ? s.Lts : s.Sts).Append(lts ? row.LtsPath : row.StsPath));

    /// <summary>Gets the total number of live readers.</summary>
    public int Total
    {
        get
        {
            lock (_gate)
            {
                return _byPath.ToArray().Sum(kv => Live(kv.Value, kv.Key));
            }
        }
    }

    /// <summary>Gets the number of live readers under the LTS root or outside it.</summary>
    /// <param name="ltsPrefix">The LTS root with a trailing separator.</param>
    /// <param name="onLts">True to count LTS readers, false for the others.</param>
    /// <returns>The count.</returns>
    public int CountOnDisk(string ltsPrefix, bool onLts)
    {
        lock (_gate)
        {
            return _byPath.ToArray().Where(kv => kv.Key.StartsWith(ltsPrefix, StringComparison.Ordinal) == onLts).Sum(kv => Live(kv.Value, kv.Key));
        }
    }

    /// <summary>Takes a snapshot of the live readers.</summary>
    /// <returns>The readers.</returns>
    public IReadOnlyList<ReaderInfo> Snapshot()
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            return _byPath.SelectMany(kv => kv.Value.Where(l => !l.Ended && (l.ExpiresAt is null || l.ExpiresAt > now))
                .Select(l => new ReaderInfo(kv.Key, l.Kind, l.AcquiredAt))).ToArray();
        }
    }

    /// <summary>Drops the transcode readers older than <paramref name="minAge"/> that <paramref name="isAlive"/> does not explain.</summary>
    /// <param name="minAge">The minimum age of a suspect.</param>
    /// <param name="isAlive">True when a session still accounts for the path.</param>
    /// <returns>The number of readers dropped.</returns>
    public int SweepLeaks(TimeSpan minAge, Func<string, bool> isAlive)
    {
        var dropped = 0;
        var now = DateTime.UtcNow;
        List<Lease> suspects;
        lock (_gate)
        {
            suspects = _byPath.Values.SelectMany(l => l).Where(l => !l.Ended && l.Kind == ArchiveReaderKind.Transcode && now - l.AcquiredAt >= minAge).ToList();
        }

        foreach (var lease in suspects)
        {
            if (!isAlive(lease.Path))
            {
                lease.Dispose();
                dropped++;
            }
        }

        return dropped;
    }

    private bool IsLts(string path) => _options.Enabled && path.StartsWith(_ltsPrefix, StringComparison.Ordinal);

    private int Live(List<Lease> list, string path)
    {
        var now = DateTime.UtcNow;
        list.RemoveAll(l => l.Ended || (l.ExpiresAt is { } e && e <= now));
        if (list.Count == 0)
        {
            _byPath.Remove(path);
        }

        return list.Count;
    }

    private void Release(Lease lease)
    {
        lock (_gate)
        {
            if (lease.Ended)
            {
                return;
            }

            lease.Ended = true;
            if (_byPath.TryGetValue(lease.Path, out var list))
            {
                list.Remove(lease);
                if (list.Count == 0)
                {
                    _byPath.Remove(lease.Path);
                }
            }
        }

        if (IsLts(lease.Path))
        {
            NoteLtsActivity();
        }

        ReaderEnded?.Invoke();
    }

    /// <summary>A live reader.</summary>
    /// <param name="Path">The path read.</param>
    /// <param name="Kind">The kind.</param>
    /// <param name="AcquiredAt">When it started.</param>
    public sealed record ReaderInfo(string Path, ArchiveReaderKind Kind, DateTime AcquiredAt);

    private sealed class Lease : IDisposable
    {
        private readonly FileReaderRegistry _owner;

        public Lease(FileReaderRegistry owner, string path, ArchiveReaderKind kind, DateTime acquiredAt, DateTime? expiresAt)
        {
            _owner = owner;
            Path = path;
            Kind = kind;
            AcquiredAt = acquiredAt;
            ExpiresAt = expiresAt;
        }

        public string Path { get; }

        public ArchiveReaderKind Kind { get; }

        public DateTime AcquiredAt { get; }

        public DateTime? ExpiresAt { get; }

        public bool Ended { get; set; }

        public void Dispose() => _owner.Release(this);
    }
}
