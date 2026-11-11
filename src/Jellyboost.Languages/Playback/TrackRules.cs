using System.Globalization;
using System.Text.RegularExpressions;
using MediaBrowser.Model.Entities;

namespace Jellyboost.Languages.Playback;

/// <summary>
/// The starting subtitle rule, pure: forced subtitles are never a choice of their own, they come on by themselves when the
/// person understands the audio; otherwise full subtitles in the first language the person understands. One track stands for
/// each language (<see cref="Representative"/>). The web player's menu follows the same rule (<c>web/src/jellyboost/playback</c>).
/// </summary>
public static partial class TrackRules
{
    /// <summary>A track with fewer lines than this share of the fullest track in its language carries only the foreign lines.</summary>
    public const double ForcedLineShare = 0.25;

    // ISO 639-2 bibliographic codes .NET does not know (it has the terminology ones: fra, deu…)
    private static readonly Dictionary<string, string> Bibliographic = new(StringComparer.Ordinal)
    {
        ["fre"] = "fr", ["ger"] = "de", ["dut"] = "nl", ["chi"] = "zh", ["cze"] = "cs", ["gre"] = "el", ["per"] = "fa",
        ["rum"] = "ro", ["ice"] = "is", ["may"] = "ms", ["alb"] = "sq", ["arm"] = "hy", ["baq"] = "eu", ["bur"] = "my",
        ["geo"] = "ka", ["mac"] = "mk", ["mao"] = "mi", ["slo"] = "sk", ["tib"] = "bo", ["wel"] = "cy",
    };

    private static readonly Lazy<Dictionary<string, string>> ThreeLetter = new(() => CultureInfo.GetCultures(CultureTypes.NeutralCultures)
        .Where(c => c.TwoLetterISOLanguageName.Length == 2)
        .GroupBy(c => c.ThreeLetterISOLanguageName, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.First().TwoLetterISOLanguageName, StringComparer.Ordinal));

    private static readonly HashSet<string> Undefined = new(StringComparer.Ordinal) { string.Empty, "und", "unk", "mul", "zxx", "mis" };

    /// <summary>The language of a stream as an ISO 639-1 code (<c>fre</c>, <c>fra</c>, <c>fr-CA</c> → <c>fr</c>); null when undefined.</summary>
    /// <param name="language">The stream's language tag.</param>
    /// <returns>The code, or null.</returns>
    public static string? Code(string? language)
    {
        var tag = LanguageTags.Base(language);
        if (Undefined.Contains(tag))
        {
            return null;
        }

        if (tag.Length == 3)
        {
            return Bibliographic.TryGetValue(tag, out var b) ? b : ThreeLetter.Value.TryGetValue(tag, out var t) ? t : tag;
        }

        return tag;
    }

    /// <summary>Whether a subtitle carries only the foreign lines: flagged so, titled so ("FR Forced", "Forcés"), or found so by its line count.</summary>
    /// <param name="stream">The subtitle.</param>
    /// <param name="forcedByLines">The indexes of the subtitles the line count found forced.</param>
    /// <returns>Whether it is forced.</returns>
    public static bool IsForced(MediaStream stream, IReadOnlySet<int>? forcedByLines = null)
        => stream.IsForced || (stream.Title is { } title && ForcedTitle().IsMatch(title)) || (forcedByLines?.Contains(stream.Index) ?? false);

    /// <summary>Whether a subtitle is for the deaf and hard of hearing: flagged so, or titled SDH / CC / HI.</summary>
    /// <param name="stream">The subtitle.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsHearingImpaired(MediaStream stream)
        => stream.IsHearingImpaired || (stream.Title is { } title && HearingImpairedTitle().IsMatch(title));

    /// <summary>
    /// The subtitles found forced by their line count: among the text subtitles of one language that were counted, those with
    /// fewer than <see cref="ForcedLineShare"/> of the fullest one's lines.
    /// </summary>
    /// <param name="streams">The streams.</param>
    /// <param name="lines">The line count per subtitle stream index (only the counted ones).</param>
    /// <returns>Their indexes.</returns>
    public static IReadOnlySet<int> ForcedByLines(IEnumerable<MediaStream> streams, IReadOnlyDictionary<int, int> lines)
    {
        var forced = new HashSet<int>();
        foreach (var language in streams.Where(s => s.Type == MediaStreamType.Subtitle && lines.ContainsKey(s.Index)).GroupBy(s => Code(s.Language)))
        {
            var counted = language.ToList();
            if (counted.Count < 2)
            {
                continue;
            }

            var most = counted.Max(s => lines[s.Index]);
            forced.UnionWith(counted.Where(s => lines[s.Index] < most * ForcedLineShare).Select(s => s.Index));
        }

        return forced;
    }

    /// <summary>
    /// The one track that stands for a language: not forced; plain before hearing-impaired; text before image (it shows in
    /// every player without re-encoding); then the one flagged default, ASS/SSA (keeps styling and sign positions), embedded
    /// before external; then the release's own order.
    /// </summary>
    /// <param name="streams">The subtitles of one language.</param>
    /// <param name="forcedByLines">The indexes the line count found forced.</param>
    /// <param name="hearingImpaired">Whether to stand for the hearing-impaired variant instead (the "[CC]" entry).</param>
    /// <returns>The track, or null when the language has none of that kind.</returns>
    public static MediaStream? Representative(IEnumerable<MediaStream> streams, IReadOnlySet<int>? forcedByLines = null, bool hearingImpaired = false)
        => streams
            .Where(s => s.Type == MediaStreamType.Subtitle && !IsForced(s, forcedByLines))
            .OrderBy(s => IsHearingImpaired(s) != hearingImpaired)
            .ThenBy(s => !s.IsTextSubtitleStream)
            .ThenBy(s => !s.IsDefault)
            .ThenBy(s => !IsStyled(s))
            .ThenBy(s => s.IsExternal)
            .ThenBy(s => s.Index)
            .FirstOrDefault();

    /// <summary>
    /// The forced subtitle for the audio: one in its language, of the same variant when the titles say (France's VFF, Québec's
    /// VFQ), text first; else the only forced one with no language.
    /// </summary>
    /// <param name="streams">The streams.</param>
    /// <param name="language">The audio language, as an ISO 639-1 code.</param>
    /// <param name="forcedByLines">The indexes the line count found forced.</param>
    /// <param name="audioTitle">The audio track's title, for its variant.</param>
    /// <returns>The track, or null.</returns>
    public static MediaStream? ForcedFor(IEnumerable<MediaStream> streams, string? language, IReadOnlySet<int>? forcedByLines = null, string? audioTitle = null)
    {
        var forced = streams.Where(s => s.Type == MediaStreamType.Subtitle && IsForced(s, forcedByLines)).ToList();
        var variant = Variant(audioTitle);
        var same = forced.Where(s => language is not null && Code(s.Language) == language)
            .OrderBy(s => variant is null || Variant(s.Title) != variant)
            .ThenBy(s => !s.IsTextSubtitleStream).ThenBy(s => s.IsExternal).ThenBy(s => s.Index).FirstOrDefault();
        if (same is not null)
        {
            return same;
        }

        var unknown = forced.Where(s => Code(s.Language) is null).ToList();
        return unknown.Count == 1 ? unknown[0] : null;
    }

    /// <summary>
    /// The subtitle a person starts with: their remembered full subtitle kept; with audio they understand, its forced subtitle
    /// (or none); otherwise full subtitles in the first language they understand that the file has, else as with understood
    /// audio. Null when the person declared no language: upstream's choice stays.
    /// </summary>
    /// <param name="streams">The streams of the media source.</param>
    /// <param name="audioIndex">The starting audio stream.</param>
    /// <param name="understood">The languages the person understands, ISO 639-1, in their order.</param>
    /// <param name="remembered">The person's remembered subtitle for this item, if any (-1 = off).</param>
    /// <param name="forcedByLines">The indexes the line count found forced.</param>
    /// <returns>The subtitle stream index, -1 for none, or null to keep upstream's.</returns>
    public static int? Choose(IReadOnlyList<MediaStream> streams, int? audioIndex, IReadOnlyList<string> understood, int? remembered, IReadOnlySet<int>? forcedByLines = null)
    {
        if (understood.Count == 0)
        {
            return null;
        }

        var subtitles = streams.Where(s => s.Type == MediaStreamType.Subtitle).ToList();
        if (remembered is { } r && subtitles.FirstOrDefault(s => s.Index == r) is { } kept && !IsForced(kept, forcedByLines))
        {
            return r;
        }

        var audioStream = streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.Index == audioIndex);
        var audio = Code(audioStream?.Language);
        var languages = understood.Select(Code).OfType<string>().ToList();
        if (audio is null || !languages.Contains(audio))
        {
            foreach (var language in languages)
            {
                if (Representative(subtitles.Where(s => Code(s.Language) == language), forcedByLines) is { } full)
                {
                    return full.Index;
                }
            }
        }

        return ForcedFor(subtitles, audio, forcedByLines, audioStream?.Title)?.Index ?? -1;
    }

    /// <summary>
    /// The starting audio: upstream's (the remembered track, the file's default, the preferred language) unless the person does not
    /// understand its language. French MULTI releases flag their French track as default, and upstream plays the default track
    /// before the person's language; then the first track in the first language they understand, a plain one before an audio
    /// description or a commentary.
    /// </summary>
    /// <param name="streams">The streams.</param>
    /// <param name="audioIndex">Upstream's starting audio stream.</param>
    /// <param name="languages">The languages the person listens in, most wanted first.</param>
    /// <returns>The audio stream index, or null to keep upstream's.</returns>
    public static int? ChooseAudio(IReadOnlyList<MediaStream> streams, int? audioIndex, IReadOnlyList<string> languages)
    {
        var codes = languages.Select(Code).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (codes.Count == 0)
        {
            return null;
        }

        var audio = streams.Where(s => s.Type == MediaStreamType.Audio).ToList();
        if (audio.FirstOrDefault(s => s.Index == audioIndex) is { } current && (Code(current.Language) is not { } language || codes.Contains(language)))
        {
            return null;
        }

        foreach (var code in codes)
        {
            var match = audio.Where(s => Code(s.Language) == code)
                .OrderBy(s => s.Title is { } t && DescribedTitle().IsMatch(t) ? 1 : 0)
                .ThenBy(s => s.IsDefault ? 0 : 1)
                .FirstOrDefault();
            if (match is not null)
            {
                return match.Index;
            }
        }

        return null;
    }

    /// <summary>The regional variant a track's title names: <c>ca</c> for Québec (VFQ, Canadien), <c>fr</c> for France (VFF, TrueFrench); null when it names none.</summary>
    /// <param name="title">The track title.</param>
    /// <returns>The variant, or null.</returns>
    internal static string? Variant(string? title)
    {
        if (title is null)
        {
            return null;
        }

        return QuebecTitle().IsMatch(title) ? "ca" : FranceTitle().IsMatch(title) ? "fr" : null;
    }

    private static bool IsStyled(MediaStream stream)
        => string.Equals(stream.Codec, "ass", StringComparison.OrdinalIgnoreCase) || string.Equals(stream.Codec, "ssa", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\bvfq\b|canad|qu[ée]b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuebecTitle();

    [GeneratedRegex(@"\bvff\b|\bvf2\b|truefrench|\(france\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FranceTitle();

    [GeneratedRegex(@"descri|commentar|\bad\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescribedTitle();

    [GeneratedRegex("forc", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForcedTitle();

    [GeneratedRegex(@"\b(sdh|cc|hi)\b|hearing|malentendant", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HearingImpairedTitle();
}
