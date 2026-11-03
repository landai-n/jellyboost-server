namespace Jellyboost.Archive.Arr;

/// <summary>One prefix rewrite between Jellyfin's view of the media and an arr's view.</summary>
/// <param name="JellyfinPrefix">Prefix in the Jellyfin container, e.g. /media/series.</param>
/// <param name="ArrPrefix">Prefix in the arr container, e.g. /tv.</param>
public sealed record ArrPathMapping(string JellyfinPrefix, string ArrPrefix);

/// <summary>
/// Configurable prefix maps. Defaults come from nas/containers: jellyfin.yml mounts /mnt/sts/storage as /media,
/// sonarr.yml mounts /mnt/sts/storage/series as /tv, radarr.yml mounts /mnt/sts/storage/movies as /movies.
/// </summary>
public sealed class ArrPathMapOptions
{
    /// <summary>Gets or sets the Radarr mappings.</summary>
    public IList<ArrPathMapping> Radarr { get; set; } = [new("/media/movies", "/movies")];

    /// <summary>Gets or sets the Sonarr mappings.</summary>
    public IList<ArrPathMapping> Sonarr { get; set; } = [new("/media/series", "/tv")];
}

/// <summary>The path is not covered by any mapping of the service.</summary>
public sealed class ArrPathNotMappedException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ArrPathNotMappedException"/> class.</summary>
    /// <param name="message">Message.</param>
    public ArrPathNotMappedException(string message)
        : base(message)
    {
    }
}

/// <summary>A path under the LTS root was about to be sent to an arr.</summary>
public sealed class ArrLtsPathException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="ArrLtsPathException"/> class.</summary>
    /// <param name="path">The offending path.</param>
    public ArrLtsPathException(string path)
        : base("Refusing to send an LTS path to Sonarr/Radarr: " + path)
    {
    }
}

/// <summary>Throws when a path is the LTS root or below it. The arrs must never see LTS (their scans would wake the disk).</summary>
public sealed class ArrLtsGuard
{
    private readonly Func<string?> _ltsRoot;

    /// <summary>Initializes a new instance of the <see cref="ArrLtsGuard"/> class.</summary>
    /// <param name="ltsRoot">Provides the LTS root (null or empty = no LTS configured).</param>
    public ArrLtsGuard(Func<string?> ltsRoot) => _ltsRoot = ltsRoot;

    /// <summary>Throws <see cref="ArrLtsPathException"/> if <paramref name="path"/> is under the LTS root.</summary>
    /// <param name="path">A path.</param>
    public void Ensure(string path)
    {
        var root = _ltsRoot();
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        var r = ArrPathMapper.Normalize(root);
        var p = ArrPathMapper.Normalize(path);
        if (r.Length > 0 && (p == r || p.StartsWith(r + "/", StringComparison.Ordinal)))
        {
            throw new ArrLtsPathException(path);
        }
    }
}

/// <summary>Translates paths between Jellyfin and the arrs (longest prefix wins) and applies the LTS guard.</summary>
public sealed class ArrPathMapper
{
    private readonly Func<ArrPathMapOptions> _options;
    private readonly ArrLtsGuard _guard;

    /// <summary>Initializes a new instance of the <see cref="ArrPathMapper"/> class.</summary>
    /// <param name="options">Maps (read per call).</param>
    /// <param name="guard">LTS guard.</param>
    public ArrPathMapper(Func<ArrPathMapOptions> options, ArrLtsGuard guard)
    {
        _options = options;
        _guard = guard;
    }

    /// <summary>Gets the guard.</summary>
    public ArrLtsGuard Guard => _guard;

    /// <summary>Trims trailing slashes and normalizes backslashes.</summary>
    /// <param name="path">A path.</param>
    /// <returns>The normalized path.</returns>
    public static string Normalize(string path)
    {
        var p = path.Replace('\\', '/');
        return p.Length > 1 ? p.TrimEnd('/') : p;
    }

    /// <summary>Jellyfin path to the arr's path. Throws <see cref="ArrLtsPathException"/> for LTS paths.</summary>
    /// <param name="kind">The service.</param>
    /// <param name="jellyfinPath">Path in the Jellyfin container.</param>
    /// <returns>The path in the arr container.</returns>
    public string ToArr(ArrServiceKind kind, string jellyfinPath)
    {
        _guard.Ensure(jellyfinPath);
        var p = Normalize(jellyfinPath);
        var maps = MapsOf(kind);
        var best = maps
            .Where(m => Covers(m.JellyfinPrefix, p))
            .OrderByDescending(m => Normalize(m.JellyfinPrefix).Length)
            .FirstOrDefault()
            ?? throw new ArrPathNotMappedException($"No {kind} path mapping covers {jellyfinPath}.");
        var result = Replace(p, best.JellyfinPrefix, best.ArrPrefix);
        _guard.Ensure(result);
        return result;
    }

    /// <summary>The arr's path to the Jellyfin path.</summary>
    /// <param name="kind">The service.</param>
    /// <param name="arrPath">Path in the arr container.</param>
    /// <returns>The Jellyfin path.</returns>
    public string ToJellyfin(ArrServiceKind kind, string arrPath)
    {
        var p = Normalize(arrPath);
        var best = MapsOf(kind)
            .Where(m => Covers(m.ArrPrefix, p))
            .OrderByDescending(m => Normalize(m.ArrPrefix).Length)
            .FirstOrDefault()
            ?? throw new ArrPathNotMappedException($"No {kind} path mapping covers {arrPath}.");
        var result = Replace(p, best.ArrPrefix, best.JellyfinPrefix);
        _guard.Ensure(result);
        return result;
    }

    /// <summary>Which service owns a Jellyfin path, by its mapping prefix (longest match across both).</summary>
    /// <param name="jellyfinPath">A Jellyfin path.</param>
    /// <returns>The service or null.</returns>
    public ArrServiceKind? DetectService(string jellyfinPath)
    {
        var p = Normalize(jellyfinPath);
        var r = LongestMatch(ArrServiceKind.Radarr, p);
        var s = LongestMatch(ArrServiceKind.Sonarr, p);
        if (r == 0 && s == 0)
        {
            return null;
        }

        return r >= s ? ArrServiceKind.Radarr : ArrServiceKind.Sonarr;
    }

    private static bool Covers(string prefix, string normalizedPath)
    {
        var pre = Normalize(prefix);
        return normalizedPath == pre || normalizedPath.StartsWith(pre + "/", StringComparison.Ordinal);
    }

    private static string Replace(string path, string from, string to)
    {
        var f = Normalize(from);
        var t = Normalize(to);
        var rest = path[f.Length..];
        return t == "/" ? (rest.Length == 0 ? "/" : rest) : t + rest;
    }

    private int LongestMatch(ArrServiceKind kind, string p)
        => MapsOf(kind).Where(m => Covers(m.JellyfinPrefix, p)).Select(m => Normalize(m.JellyfinPrefix).Length).DefaultIfEmpty(0).Max();

    private IEnumerable<ArrPathMapping> MapsOf(ArrServiceKind kind)
    {
        var o = _options();
        return kind == ArrServiceKind.Radarr ? o.Radarr : o.Sonarr;
    }
}
