using System.Text.Json;
using Jellyboost.Releases.Tiers;

namespace Jellyboost.Releases;

/// <summary>
/// The ladder jellyboost-grab ranks files on: the dub and subtitle languages set on its dashboard (<c>dubLanguages</c>,
/// <c>subLanguages</c> of <c>GET /settings</c>), most important first, as ISO 639-1 codes.
/// </summary>
/// <param name="Dubs">Audio wanted in these languages, besides the original.</param>
/// <param name="Subs">Subtitles wanted in these languages; the first one is required.</param>
public sealed record ReleasesLadder(IReadOnlyList<string> Dubs, IReadOnlyList<string> Subs)
{
    /// <summary>Gets grab's default ladder (dub: French; subtitles: English, French), which the measured tiers also follow.</summary>
    public static ReleasesLadder Default { get; } = new(["fr"], ["en", "fr"]);

    /// <summary>Reads the ladder from grab's settings.</summary>
    /// <param name="json">The body of <c>GET /settings</c>.</param>
    /// <returns>The ladder; null when the body has no subtitle language grab could rank on.</returns>
    public static ReleasesLadder? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? Value(string key) => settings.EnumerateArray()
                .Where(s => s.ValueKind == JsonValueKind.Object && s.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String && k.GetString() == key)
                .Select(s => s.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                .FirstOrDefault();

            var subs = Codes(Value("subLanguages"));
            return subs.Count == 0 ? null : new ReleasesLadder(Codes(Value("dubLanguages")), subs);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The ISO 639-1 code of the dub language a title is in (its tiers then need that audio), else null.</summary>
    /// <param name="originalLanguage">The title's original language, as grab or the arr says it.</param>
    /// <returns>The code, or null on the standard ladder.</returns>
    public string? DubOriginal(string? originalLanguage)
        => ReleaseTiers.IsoCode(originalLanguage) is { } code && Dubs.Contains(code) ? code : null;

    // "english, French" -> ["en", "fr"]: grab names its languages as Radarr does; an unknown one is left out
    private static List<string> Codes(string? list)
        => (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ReleaseTiers.IsoCode)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
}
