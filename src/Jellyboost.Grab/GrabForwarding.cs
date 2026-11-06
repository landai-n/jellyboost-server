using System.Text.RegularExpressions;

namespace Jellyboost.Grab;

/// <summary>
/// The calls of jellyboost-grab the dashboard may make through <c>Jellyboost/Grab/{path}</c>: the grab dashboard pages'
/// (downloads, wanted, upgrades with the dub marks, seeding, events, settings with the tier preview). Anything else, <c>/lookup</c> and the file calls among them,
/// stays with Jellyboost's own code.
/// </summary>
public static partial class GrabForwarding
{
    private static readonly (string Method, Regex Path)[] Allowed =
    [
        ("GET", Allow()),
        ("PATCH", new Regex("^settings$", RegexOptions.CultureInvariant)),
        ("POST", new Regex(@"^(titles/\d+/(stop|upgrade|search|dub|french-dub)|settings/preview)$", RegexOptions.CultureInvariant)),
        ("DELETE", new Regex(@"^(downloads/\d+|seeding/\d+|titles/\d+/upgrade)$", RegexOptions.CultureInvariant)),
    ];

    /// <summary>Whether the dashboard may make this call.</summary>
    /// <param name="method">The HTTP method.</param>
    /// <param name="path">grab's path, without a leading slash or the query string.</param>
    /// <returns>True when it is one of the dashboard's calls.</returns>
    public static bool IsAllowed(string method, string path)
        => Allowed.Any(a => string.Equals(a.Method, method, StringComparison.OrdinalIgnoreCase) && a.Path.IsMatch(path));

    [GeneratedRegex(@"^(health|settings|downloads|seeding|wanted|titles|titles/\d+|events)$", RegexOptions.CultureInvariant)]
    private static partial Regex Allow();
}
