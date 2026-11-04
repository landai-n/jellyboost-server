using System.Collections.Concurrent;
using System.Reflection;
using Jellyboost.Archive;
using Jellyboost.Archive.Arr;
using Jellyfin.Server.Integration.Tests;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.IO;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyboost.Integration.Tests;

/// <summary>Records every call that touches a path under the LTS root, and every ffprobe call.</summary>
public sealed class AccessLog
{
    // string-only helpers that never reach the disk
    private static readonly HashSet<string> PureMethods = new() { "IsPathFile", "GetValidFilename", "MakeAbsolutePath", "ContainsSubPath", "AreEqual", "IsShortcut" };

    private readonly ConcurrentQueue<string> _hits = new();
    private readonly ConcurrentQueue<string> _encoderCalls = new();
    private readonly ConcurrentQueue<string> _probed = new();
    private int _probes;

    public AccessLog(string ltsRoot)
    {
        LtsRoot = Path.TrimEndingDirectorySeparator(ltsRoot) + Path.DirectorySeparatorChar;
    }

    public string LtsRoot { get; }

    /// <summary>Gets the calls on LTS paths made through the (wrapped) IFileSystem since the last reset.</summary>
    public IReadOnlyList<string> LtsHits => _hits.ToArray();

    /// <summary>Gets the number of ffprobe calls (IMediaEncoder.GetMediaInfo) since the last reset.</summary>
    public int Probes => Volatile.Read(ref _probes);

    /// <summary>Gets the IMediaEncoder methods called since the last reset (property getters excluded).</summary>
    /// <summary>Gets the paths ffprobe was asked about since the last reset.</summary>
    public IReadOnlyList<string> ProbedPaths => _probed.ToArray();

    public IReadOnlyList<string> EncoderCalls => _encoderCalls.ToArray();

    public void Reset()
    {
        _hits.Clear();
        _encoderCalls.Clear();
        _probed.Clear();
        Interlocked.Exchange(ref _probes, 0);
    }

    public void OnCall(string interfaceName, MethodInfo method, object?[]? args)
    {
        if (method.Name == nameof(IMediaEncoder.GetMediaInfo))
        {
            Interlocked.Increment(ref _probes);
            if (args is { Length: > 0 } && args[0] is MediaBrowser.Controller.MediaEncoding.MediaInfoRequest request)
            {
                _probed.Enqueue(request.MediaSource?.Path ?? "?");
            }
        }

        if (interfaceName == nameof(IMediaEncoder) && !method.Name.StartsWith("get_", StringComparison.Ordinal))
        {
            _encoderCalls.Enqueue(method.Name);
        }

        foreach (var arg in args ?? [])
        {
            var path = arg switch
            {
                string s => s,
                FileSystemMetadata m => m.FullName,
                _ => null,
            };

            if (path is not null && path.StartsWith(LtsRoot, StringComparison.Ordinal) && !PureMethods.Contains(method.Name))
            {
                var frames = new System.Diagnostics.StackTrace(2, false).GetFrames()
                    .Select(f => f.GetMethod())
                    .Where(m => m?.DeclaringType?.FullName is { } n && (n.StartsWith("Emby.", StringComparison.Ordinal) || n.StartsWith("MediaBrowser.", StringComparison.Ordinal) || n.StartsWith("Jellyfin.", StringComparison.Ordinal) || n.StartsWith("Jellyboost.", StringComparison.Ordinal)) && !n.Contains("RecordingProxy", StringComparison.Ordinal))
                    .Take(6)
                    .Select(m => m!.DeclaringType!.Name + "." + m.Name);
                _hits.Enqueue($"{interfaceName}.{method.Name}({path}) <- {string.Join(" < ", frames)}");
            }
        }
    }
}

/// <summary>Generic decorator: forwards every call to the real service and tells the <see cref="AccessLog"/> about it.</summary>
public class RecordingProxy : DispatchProxy
{
    private object _target = null!;
    private AccessLog _log = null!;
    private string _name = string.Empty;

    public static T Wrap<T>(T target, AccessLog log)
        where T : class
    {
        var proxy = Create<T, RecordingProxy>();
        var p = (RecordingProxy)(object)proxy;
        p._target = target;
        p._log = log;
        p._name = typeof(T).Name;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        _log.OnCall(_name, targetMethod!, args);
        try
        {
            return targetMethod!.Invoke(_target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}

/// <summary>How an <see cref="ArchiveFactory"/> is set up.</summary>
/// <param name="Enabled">Register the LTS root through DI (otherwise the named configuration / environment decides).</param>
/// <param name="Root">The directory holding sts, lts and data; null for a fresh temp directory.</param>
public sealed record ArchiveFactoryOptions(bool Enabled = true, string? Root = null);

/// <summary>
/// The Jellyfin test server with temp STS and LTS directories, the archive switched on, and the file system and ffprobe
/// wrapped so tests can assert that nothing under LTS is touched and nothing is re-probed.
/// </summary>
public class ArchiveFactory : JellyfinApplicationFactory
{
    private readonly bool _enabled;

    public ArchiveFactory()
        : this(new ArchiveFactoryOptions())
    {
    }

    internal ArchiveFactory(ArchiveFactoryOptions options)
    {
        _enabled = options.Enabled;
        Root = options.Root ?? (Environment.GetEnvironmentVariable("JB_TEST_ROOT") is { Length: > 0 } r
            ? Path.Combine(r, "jb-" + Guid.NewGuid().ToString("N")[..8])
            : Path.Combine(Path.GetTempPath(), "jb-archive-" + Guid.NewGuid().ToString("N")[..8]));
        Sts = Path.Combine(Root, "sts");

        // LTS can be a separate mount (docker --tmpfs /jb-lts:rw,strictatime) so that atime exposes plain System.IO reads too
        Lts = Environment.GetEnvironmentVariable("JB_TEST_LTS") is { Length: > 0 } l
            ? Path.Combine(l, "lts-" + Path.GetFileName(Root))
            : Path.Combine(Root, "lts");
        Directory.CreateDirectory(Sts);
        Directory.CreateDirectory(Lts);
        Log = new AccessLog(Lts);
    }

    /// <summary>Gets the options the archive runs with in tests: no free-space margins, quick retries, a small copy buffer.</summary>
    public ArchiveOptions Options { get; private set; } = null!;

    /// <summary>Gets the disk info the mover asks; tests set <see cref="TestDiskInfo.FreeBytes"/> to simulate a full volume.</summary>
    public TestDiskInfo Disk { get; } = new();

    /// <summary>Gets the stub that stands in for Sonarr/Radarr.</summary>
    public StubArrClient Arr { get; } = new();

    /// <summary>Gets the stub that stands in for TMDB's images in other languages (no TMDB in the tests).</summary>
    public FakeTmdbImages Images { get; } = new();

    public string Root { get; }

    public string Sts { get; }

    public string Lts { get; }

    public AccessLog Log { get; }

    /// <summary>Gets or sets the access token of the admin user, once the startup wizard was completed.</summary>
    public string? Token { get; set; }

    protected override string DataRoot => Path.Combine(Root, "data");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            Options = new ArchiveOptions
            {
                LtsRoot = _enabled ? Lts : null,
                StsFreeSpaceMarginBytes = 0,
                LtsFreeSpaceMarginBytes = 0,
                CopyBufferBytes = 64 * 1024,
                ThrottleWhileStreamingBytesPerSecond = 0,
                RetryBackoff = TimeSpan.FromMilliseconds(100),
                DeferralDelay = TimeSpan.FromMinutes(10),
                TickInterval = TimeSpan.FromMilliseconds(100),
                ArrRetryInterval = TimeSpan.FromMilliseconds(100),
                PrewarmBytes = 0, // tests that exercise the prewarm switch it on; the scan tests assert LTS is untouched
            };
            if (_enabled)
            {
                services.AddSingleton(Options);
            }

            services.AddSingleton<IArchiveDiskInfo>(Disk);
            services.AddSingleton<IArrArchiveClient>(Arr);
            services.AddSingleton<Jellyboost.Languages.Tmdb.ITmdbImageSource>(Images);

            Decorate<IFileSystem>(services);
            Decorate<IMediaEncoder>(services);
        });
    }

    private void Decorate<T>(IServiceCollection services)
        where T : class
    {
        var original = services.Last(d => d.ServiceType == typeof(T));
        services.AddSingleton<T>(sp =>
        {
            var inner = original.ImplementationFactory is not null
                ? original.ImplementationFactory(sp)
                : original.ImplementationInstance ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!);
            return RecordingProxy.Wrap((T)inner, Log);
        });
    }
}

/// <summary>Disk info with per-volume overrides, so a test can fill STS or LTS.</summary>
public sealed class TestDiskInfo : IArchiveDiskInfo
{
    private readonly SystemArchiveDiskInfo _real = new();

    /// <summary>Gets or sets the free space reported for paths under <see cref="Prefix"/> (null = the real value).</summary>
    public long? FreeBytes { get; set; }

    /// <summary>Gets or sets the path prefix the override applies to.</summary>
    public string? Prefix { get; set; }

    /// <summary>Gets the volumes whose numbers are simulated: a path under <c>Prefix</c> is on that volume, with that size and free space.</summary>
    public List<(string Prefix, long Total, long Free)> Volumes { get; } = new();

    public long GetFreeBytes(string path)
        => Volume(path) is { } v ? v.Free : FreeBytes is { } f && Prefix is not null && path.StartsWith(Prefix, StringComparison.Ordinal) ? f : _real.GetFreeBytes(path);

    public long GetTotalBytes(string path) => Volume(path) is { } v ? v.Total : _real.GetTotalBytes(path);

    public string GetVolumeId(string path)
        => Volume(path) is { } v ? v.Prefix : Prefix is not null && path.StartsWith(Prefix, StringComparison.Ordinal) ? Prefix : _real.GetVolumeId(path);

    private (string Prefix, long Total, long Free)? Volume(string path)
    {
        foreach (var v in Volumes.OrderByDescending(v => v.Prefix.Length))
        {
            if (path.StartsWith(v.Prefix, StringComparison.Ordinal))
            {
                return v;
            }
        }

        return null;
    }
}

/// <summary>A scriptable stand-in for the Sonarr/Radarr client: records calls, can be switched "down".</summary>
public sealed class StubArrClient : IArrArchiveClient
{
    private readonly object _gate = new();
    private readonly List<string> _calls = new();

    /// <summary>Gets or sets a value indicating whether the arr is unreachable (every call is skipped).</summary>
    public bool Down { get; set; }

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return _calls.ToArray();
            }
        }
    }

    public IReadOnlyList<ArrTarget> SnapshotTargets { get; private set; } = [];

    /// <summary>Gets or sets a callback run when the client is asked for a snapshot.</summary>
    public Action? OnSnapshot { get; set; }

    public void Reset()
    {
        lock (_gate)
        {
            _calls.Clear();
        }

        SnapshotTargets = [];
        Titles = null;
        OnRescan = null;
        Down = false;
    }

    public Task<ArrSnapshot> SnapshotAsync(ArrTarget target, CancellationToken ct = default)
    {
        Record("snapshot");
        OnSnapshot?.Invoke();
        SnapshotTargets = [.. SnapshotTargets, target];
        if (Down)
        {
            return Task.FromResult(new ArrSnapshot { Captured = false, SkipReason = ArrSkipReason.Unreachable, CreatedAt = DateTimeOffset.UtcNow, Target = target });
        }

        return Task.FromResult(new ArrSnapshot
        {
            Captured = true,
            CreatedAt = DateTimeOffset.UtcNow,
            Target = target,
            Movie = target.Service == ArrServiceKind.Radarr ? new ArrMovieSnapshot(7, target.TmdbId, target.ImdbId, "Stub", true, 1, "/movies/Stub", null) : null,
        });
    }

    public Task<ArrOperationResult> UnmonitorAsync(ArrSnapshot snapshot, CancellationToken ct = default)
    {
        Record("unmonitor");
        return Task.FromResult(Down
            ? new ArrOperationResult(ArrOutcome.Skipped, ArrSkipReason.Unreachable, "down", false, null, [], snapshot)
            : new ArrOperationResult(ArrOutcome.Done, null, null, false, null, [], snapshot with { Unmonitored = true }));
    }

    public Task<ArrOperationResult> PruneAsync(ArrSnapshot snapshot, bool deleteFiles, CancellationToken ct = default)
    {
        Record(deleteFiles ? "prune-delete" : "prune-unmonitor");
        return Task.FromResult(Down
            ? new ArrOperationResult(ArrOutcome.Skipped, ArrSkipReason.Unreachable, "down", false, null, [], snapshot)
            : new ArrOperationResult(ArrOutcome.Done, null, null, false, null, [], snapshot with { Unmonitored = true }));
    }

    public Task<ArrOperationResult> RestoreAsync(ArrSnapshot snapshot, CancellationToken ct = default)
    {
        Record("restore");
        return Task.FromResult(Down
            ? new ArrOperationResult(ArrOutcome.Skipped, ArrSkipReason.Unreachable, "down", false, null, [], snapshot)
            : new ArrOperationResult(ArrOutcome.Done, null, null, true, true, [], snapshot with { Unmonitored = false }));
    }

    public Task<ArrResolvedPath?> ResolveAsync(string jellyfinPath, CancellationToken ct = default) => Task.FromResult<ArrResolvedPath?>(null);

    /// <summary>Gets or sets what the stub answers to a title lookup (null = the arr has no such title).</summary>
    public Func<ArrTitleQuery, ArrTitleInfo?>? Titles { get; set; }

    /// <summary>Gets or sets a callback run when the arr is asked to rescan a title.</summary>
    public Action<ArrTitleQuery>? OnRescan { get; set; }

    public Task<ArrTitleInfo?> FindTitleAsync(ArrTitleQuery query, CancellationToken ct = default)
    {
        Record("find-title");
        if (Down)
        {
            throw new ArrUnavailableException(ArrSkipReason.Unreachable, "down");
        }

        return Task.FromResult(Titles?.Invoke(query));
    }

    public Task<bool> RescanTitleAsync(ArrTitleQuery query, CancellationToken ct = default)
    {
        Record("rescan");
        if (Down)
        {
            return Task.FromResult(false);
        }

        OnRescan?.Invoke(query);
        return Task.FromResult(true);
    }

    private void Record(string call)
    {
        lock (_gate)
        {
            _calls.Add(call);
        }
    }
}
