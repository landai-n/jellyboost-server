namespace Jellyboost.Grab;

/// <summary>
/// Throws when a path is the LTS root or below it. jellyboost-grab must never see an archive path (its scans and measurements
/// would wake the disk), so every path <see cref="GrabClient"/> sends goes through here.
/// </summary>
public sealed class GrabLtsGuard
{
    private readonly Func<string?> _ltsRoot;

    /// <summary>Initializes a new instance of the <see cref="GrabLtsGuard"/> class.</summary>
    /// <param name="ltsRoot">Provides the LTS root (null or empty = no LTS configured).</param>
    public GrabLtsGuard(Func<string?> ltsRoot) => _ltsRoot = ltsRoot;

    /// <summary>Trims trailing slashes and normalizes backslashes.</summary>
    /// <param name="path">A path.</param>
    /// <returns>The normalized path.</returns>
    public static string Normalize(string path)
    {
        var p = path.Replace('\\', '/');
        return p.Length > 1 ? p.TrimEnd('/') : p;
    }

    /// <summary>Throws <see cref="GrabException"/> (<see cref="GrabFailure.LtsPath"/>) if <paramref name="path"/> is under the LTS root.</summary>
    /// <param name="path">A path.</param>
    public void Ensure(string path)
    {
        var root = _ltsRoot();
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        var r = Normalize(root);
        var p = Normalize(path);
        if (r.Length > 0 && (p == r || p.StartsWith(r + "/", StringComparison.Ordinal)))
        {
            throw new GrabException(GrabFailure.LtsPath, "Refusing to send an LTS path to jellyboost-grab: " + path);
        }
    }
}
