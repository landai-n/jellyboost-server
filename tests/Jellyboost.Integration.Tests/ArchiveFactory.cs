using System.Collections.Concurrent;
using System.Reflection;
using Jellyboost.Archive;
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
    public IReadOnlyList<string> EncoderCalls => _encoderCalls.ToArray();

    public void Reset()
    {
        _hits.Clear();
        _encoderCalls.Clear();
        Interlocked.Exchange(ref _probes, 0);
    }

    public void OnCall(string interfaceName, MethodInfo method, object?[]? args)
    {
        if (method.Name == nameof(IMediaEncoder.GetMediaInfo))
        {
            Interlocked.Increment(ref _probes);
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
            if (_enabled)
            {
                services.AddSingleton(new ArchiveOptions { LtsRoot = Lts });
            }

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
