using System.Text.RegularExpressions;

namespace Jellyboost.Releases.Tiers;

/// <summary>Languages found in a file, as canonical keys (<c>english</c>, <c>french</c>, <c>und</c>, ...). <c>Streams</c> in tiers.py.</summary>
/// <param name="Audio">One key per audio stream.</param>
/// <param name="Subs">One key per subtitle stream.</param>
public sealed record TierStreams(IReadOnlyList<string> Audio, IReadOnlyList<string> Subs);

/// <summary>The measured tier of a file. <c>Tier</c> in tiers.py.</summary>
/// <param name="Value">1 to 4 (the ladder), or <see cref="ReleaseTiers.Floor"/>.</param>
/// <param name="Ladder">standard or french.</param>
/// <param name="Original">Has the original audio (French ladder: French audio).</param>
/// <param name="FrAudio">Has French audio.</param>
/// <param name="EnSubs">Has English subtitles.</param>
/// <param name="FrSubs">Has French subtitles.</param>
public sealed record MeasuredTier(int Value, string Ladder, bool Original, bool FrAudio, bool EnSubs, bool FrSubs)
{
    /// <summary>Gets a value indicating whether the file is below the ladder.</summary>
    public bool IsFloor => Value >= ReleaseTiers.Floor;
}

/// <summary>
/// The release tiers of <c>service/arr_releases/tiers.py</c> (<c>lang_key</c>, <c>rank</c>, <c>measure</c>, <c>covers</c>, <c>lost</c>, <c>effective</c>), ported
/// rule for rule: what a file actually has, from its stream languages. Keep it identical to the Python; the unit tests mirror the
/// Python cases. Tiers are integers, lower is better.
/// <code>
/// standard ladder (original language is not French)
///   1  original audio + French audio, English + French subs
///   2  original audio + French audio, English subs
///   3  original audio,                English + French subs
///   4  original audio,                English subs
///   5  English audio (with or without French), no English subs: last acceptable
/// French ladder (original language is French)
///   1  French audio, English + French subs
///   2  French audio, English subs
///   3  French audio, French subs
///   4  French audio, no subs
/// FLOOR (6): below the ladder
/// </code>
/// When no French dub exists at all, the standard tiers 3-5 count as 1-3 (<see cref="Effective"/>).
/// </summary>
public static class ReleaseTiers
{
    /// <summary>Below the ladder.</summary>
    public const int Floor = 6;

    /// <summary>Standard ladder: English audio without English subs.</summary>
    public const int Last = 5;

    /// <summary>The best tier.</summary>
    public const int Best = 1;

    /// <summary>The standard ladder.</summary>
    public const string Standard = "standard";

    /// <summary>The French ladder.</summary>
    public const string French = "french";

    /// <summary>A French dub exists.</summary>
    public const string DubYes = "yes";

    /// <summary>No French dub exists.</summary>
    public const string DubNone = "none";

    /// <summary>Not known whether a French dub exists.</summary>
    public const string DubUnknown = "unknown";

    // Language names as Radarr/Sonarr spell them -> ISO 639 codes seen in files (LANG_CODES in tiers.py, same order).
    private static readonly (string Name, string[] Codes)[] LangCodes =
    [
        ("english", ["eng", "en"]),
        ("french", ["fre", "fra", "fr"]),
        ("japanese", ["jpn", "ja"]),
        ("korean", ["kor", "ko"]),
        ("spanish", ["spa", "es"]),
        ("spanish (latino)", ["spa", "es"]),
        ("romanian", ["rum", "ron", "ro"]),
        ("thai", ["tha", "th"]),
        ("german", ["ger", "deu", "de"]),
        ("italian", ["ita", "it"]),
        ("portuguese", ["por", "pt"]),
        ("portuguese (brazil)", ["por", "pt"]),
        ("dutch", ["dut", "nld", "nl"]),
        ("chinese", ["chi", "zho", "zh", "cmn", "yue"]),
        ("russian", ["rus", "ru"]),
        ("hindi", ["hin", "hi"]),
        ("telugu", ["tel", "te"]),
        ("tamil", ["tam", "ta"]),
        ("bengali", ["ben", "bn"]),
        ("swedish", ["swe", "sv"]),
        ("danish", ["dan", "da"]),
        ("norwegian", ["nor", "nob", "nno", "no", "nb"]),
        ("finnish", ["fin", "fi"]),
        ("polish", ["pol", "pl"]),
        ("turkish", ["tur", "tr"]),
        ("arabic", ["ara", "ar"]),
        ("hebrew", ["heb", "he"]),
        ("greek", ["gre", "ell", "el"]),
        ("czech", ["cze", "ces", "cs"]),
        ("hungarian", ["hun", "hu"]),
        ("ukrainian", ["ukr", "uk"]),
        ("vietnamese", ["vie", "vi"]),
        ("indonesian", ["ind", "id"]),
        ("persian", ["per", "fas", "fa"]),
        ("icelandic", ["ice", "isl", "is"]),
    ];

    private static readonly HashSet<string> Undefined = new(StringComparer.Ordinal) { string.Empty, "und", "unk", "unknown", "mis", "zxx", "mul" };

    private static readonly Regex EnglishTitle = new(@"\beng?\b", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex ForcedTitle = new(@"forc", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FrenchTitle = new(@"\b(vff|vfq|vf|vostfr|fr)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Canonical key for a language name or code (<c>English</c>, <c>eng</c>, <c>en</c> all give <c>english</c>).</summary>
    /// <param name="name">A language name or ISO code.</param>
    /// <returns>The key; <c>und</c> for an undefined language; the lower-cased input for an unknown one.</returns>
    public static string LangKey(string? name)
    {
        var v = (name ?? string.Empty).Trim().ToLowerInvariant();
        if (v is "francais" or "français" or "vf" or "vff" or "truefrench")
        {
            return French;
        }

        foreach (var (key, _) in LangCodes)
        {
            if (key == v)
            {
                return v;
            }
        }

        foreach (var (key, codes) in LangCodes)
        {
            if (Array.IndexOf(codes, v) >= 0)
            {
                return key;
            }
        }

        return Undefined.Contains(v) ? "und" : v;
    }

    /// <summary>The ISO 639-1 code of a language name or code (<c>English</c>, <c>eng</c>, <c>en</c> all give <c>en</c>).</summary>
    /// <param name="name">A language name or ISO code.</param>
    /// <returns>The code; null for an undefined or unknown language.</returns>
    public static string? IsoCode(string? name)
    {
        var key = LangKey(name);
        foreach (var (k, codes) in LangCodes)
        {
            if (k == key)
            {
                return Array.Find(codes, c => c.Length == 2);
            }
        }

        return null;
    }

    /// <summary>The language a stream title gives away (<c>_title_lang</c> in tiers.py).</summary>
    /// <param name="title">The stream title.</param>
    /// <returns>english, french or null.</returns>
    public static string? TitleLang(string? title)
    {
        var t = (title ?? string.Empty).ToLowerInvariant();
        if (t.Contains("english", StringComparison.Ordinal) || EnglishTitle.IsMatch(t))
        {
            return "english";
        }

        if (t.Contains("french", StringComparison.Ordinal) || t.Contains("français", StringComparison.Ordinal) || t.Contains("francais", StringComparison.Ordinal) || FrenchTitle.IsMatch(t))
        {
            return French;
        }

        return null;
    }

    /// <summary>The key of one stream from its language tag and title (<c>streams_from_ffprobe</c>): an undefined language falls back to what the title says.</summary>
    /// <param name="language">The language tag.</param>
    /// <param name="title">The stream title.</param>
    /// <returns>The key.</returns>
    public static string StreamLang(string? language, string? title)
    {
        var lang = LangKey(language);
        return lang == "und" ? TitleLang(title) ?? "und" : lang;
    }

    /// <summary>
    /// Whether a subtitle is forced: flagged so, or titled so ("FR Forced", "Forcés"). A forced subtitle carries only the
    /// foreign lines, so it does not give the file subtitles in its language (as jellyboost-grab and its align worker count them).
    /// </summary>
    /// <param name="isForced">The stream's forced flag.</param>
    /// <param name="title">The stream title.</param>
    /// <returns>Whether it is forced.</returns>
    public static bool IsForced(bool isForced, string? title) => isForced || (title is not null && ForcedTitle.IsMatch(title));

    /// <summary>Whether a language is French (the original language that selects the French ladder).</summary>
    /// <param name="originalLanguage">The original language as the arr says it.</param>
    /// <returns>The ladder.</returns>
    public static string LadderOf(string? originalLanguage) => LangKey(originalLanguage) == French ? French : Standard;

    /// <summary>The tier of a combination of features (<c>rank</c>).</summary>
    /// <param name="ladder">standard or french.</param>
    /// <param name="original">Has the original audio.</param>
    /// <param name="frAudio">Has French audio.</param>
    /// <param name="en">Has English subtitles.</param>
    /// <param name="fr">Has French subtitles.</param>
    /// <param name="enAudio">Has English audio.</param>
    /// <returns>1 to 5, or <see cref="Floor"/>.</returns>
    public static int Rank(string ladder, bool original, bool frAudio, bool en, bool fr, bool enAudio = false)
    {
        if (ladder == French)
        {
            if (!frAudio)
            {
                return Floor;
            }

            if (en && fr)
            {
                return 1;
            }

            if (en)
            {
                return 2;
            }

            return fr ? 3 : 4;
        }

        if (!original || !en)
        {
            return enAudio ? Last : Floor;
        }

        if (frAudio)
        {
            return fr ? 1 : 2;
        }

        return fr ? 3 : 4;
    }

    /// <summary>The tier of a file from its stream languages and the original language of the title (<c>measure</c>).</summary>
    /// <param name="streams">The languages found in the file.</param>
    /// <param name="originalLanguage">The original language as the arr says it; null or empty when unknown (any audio then counts as the original).</param>
    /// <returns>The tier.</returns>
    public static MeasuredTier Measure(TierStreams streams, string? originalLanguage)
    {
        var ladder = LadderOf(originalLanguage);
        var orig = LangKey(originalLanguage);
        var audio = streams.Audio;
        var onlyUnd = audio.Count == 1 && audio[0] == "und";
        var hasOrig = onlyUnd || (orig is not ("" or "und") && audio.Contains(orig));
        if (orig is "" or "und")
        {
            hasOrig = audio.Count > 0; // original language unknown: any audio counts
        }

        var frAudio = audio.Contains(French) || (ladder == French && onlyUnd);
        var en = streams.Subs.Contains("english");
        var fr = streams.Subs.Contains(French);
        var enAudio = audio.Contains("english") || (orig == "english" && onlyUnd);
        var t = Rank(ladder, hasOrig, frAudio, en, fr, enAudio);
        return new MeasuredTier(t, ladder, ladder == Standard ? hasOrig : frAudio, frAudio, en, fr);
    }

    /// <summary>Gets the languages the ladder serves, in display order (<c>HOUSEHOLD</c>).</summary>
    public static IReadOnlyList<string> Household { get; } = [French, "english"];

    /// <summary>
    /// The household languages a file serves (<c>covers</c>): a language is served by an audio or a subtitle track in it; a lone
    /// undefined audio track is the original audio, as in <see cref="Measure"/>.
    /// </summary>
    /// <param name="streams">The languages found in the file.</param>
    /// <param name="originalLanguage">The original language as the arr says it.</param>
    /// <returns>The served languages, in <see cref="Household"/> order.</returns>
    public static IReadOnlyList<string> Covers(TierStreams streams, string? originalLanguage)
    {
        var orig = LangKey(originalLanguage);
        var audio = streams.Audio;
        var onlyUnd = audio.Count == 1 && audio[0] == "und";
        return Household.Where(lang => audio.Contains(lang) || streams.Subs.Contains(lang) || (onlyUnd && orig == lang)).ToArray();
    }

    /// <summary>The household languages the current file serves and the candidate would not (<c>lost</c>): the coverage guard.</summary>
    /// <param name="current">The languages of the current file.</param>
    /// <param name="candidate">The languages of the replacement.</param>
    /// <param name="originalLanguage">The original language as the arr says it.</param>
    /// <returns>The languages lost, in <see cref="Household"/> order; empty when the replacement keeps them all.</returns>
    public static IReadOnlyList<string> Lost(TierStreams current, TierStreams candidate, string? originalLanguage)
    {
        var keep = Covers(candidate, originalLanguage);
        return Covers(current, originalLanguage).Where(lang => !keep.Contains(lang)).ToArray();
    }

    /// <summary>The tier relative to what exists: without any French dub the French-audio tiers are out of reach, so T3/T4/T5 count as T1/T2/T3 (standard ladder).</summary>
    /// <param name="tier">The measured tier; null = unknown.</param>
    /// <param name="ladder">standard or french.</param>
    /// <param name="dub">yes, none or unknown.</param>
    /// <returns>The effective tier.</returns>
    public static int? Effective(int? tier, string ladder, string? dub)
    {
        if (tier is null || ladder != Standard || dub != DubNone || tier is not (3 or 4 or Last))
        {
            return tier;
        }

        return tier - 2;
    }

    /// <summary>The label of a tier (<c>label</c>).</summary>
    /// <param name="tier">The tier.</param>
    /// <returns>unknown, below floor or T1 to T5.</returns>
    public static string Label(int? tier)
        => tier is null ? "unknown" : tier >= Floor ? "below floor" : "T" + tier.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
