using Jellyboost.Languages.Playback;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyboost.Languages.Tests;

public class TrackRulesTests
{
    private static MediaStream Audio(int index, string lang) => new() { Type = MediaStreamType.Audio, Index = index, Language = lang };

    private static MediaStream Sub(int index, string lang, string codec = "subrip", bool forced = false, string? title = null, bool hi = false, bool isDefault = false, bool external = false)
        => new() { Type = MediaStreamType.Subtitle, Index = index, Language = lang, Codec = codec, IsForced = forced, Title = title, IsHearingImpaired = hi, IsDefault = isDefault, IsExternal = external };

    // Mockingjay (LiHDL): English audio; FR Forced, FR Full, ENG Full, ENG SDH (text), ENG PGS
    private static List<MediaStream> Mockingjay() =>
    [
        Audio(1, "eng"),
        Sub(2, "fre", title: "FR Forced : SRT"),
        Sub(3, "fre", title: "FR Full : SRT"),
        Sub(4, "eng", title: "ENG Full : SRT"),
        Sub(5, "eng", title: "ENG SDH : SRT"),
        Sub(6, "eng", codec: "PGSSUB"),
    ];

    [Theory]
    [InlineData("fre", "fr")]
    [InlineData("fra", "fr")]
    [InlineData("fr-CA", "fr")]
    [InlineData("eng", "en")]
    [InlineData("ger", "de")]
    [InlineData("deu", "de")]
    [InlineData("ind", "id")]
    [InlineData("und", null)]
    [InlineData(null, null)]
    public void Code_OneTwoLetterCodePerLanguage(string? tag, string? expected) => Assert.Equal(expected, TrackRules.Code(tag));

    [Fact]
    public void UnderstoodAudio_TheForcedSubtitleOfThatLanguage()
    {
        // The Substance for an English reader: English audio, a forced English subtitle, Spanish ones
        List<MediaStream> streams = [Audio(1, "eng"), Sub(3, "eng", forced: true), Sub(4, "spa")];
        Assert.Equal(3, TrackRules.Choose(streams, 1, ["en"], null));
    }

    [Fact]
    public void UnderstoodAudio_NoForcedSubtitle_None()
        => Assert.Equal(-1, TrackRules.Choose([Audio(1, "eng"), Sub(2, "eng"), Sub(3, "fre")], 1, ["en", "fr"], null));

    [Fact]
    public void ForcedByTitleOnly_Counts()
    {
        // a French film's French audio: "FR Forced" is the forced one though not flagged
        List<MediaStream> streams = [Audio(1, "fre"), .. Mockingjay().Where(s => s.Type == MediaStreamType.Subtitle)];
        Assert.Equal(2, TrackRules.Choose(streams, 1, ["fr", "en"], null));
    }

    [Fact]
    public void AudioNotUnderstood_FullSubtitlesInTheFirstUnderstoodLanguage()
    {
        // Mockingjay for a French reader: the full French one, not the forced one
        Assert.Equal(3, TrackRules.Choose(Mockingjay(), 1, ["fr"], null));
        // an Indonesian reader with English second, English audio: they understand it, so no full subtitles
        Assert.Equal(-1, TrackRules.Choose(Mockingjay(), 1, ["id", "en"], null));
        // an Italian and French reader: no Italian subtitle, so the full French one
        Assert.Equal(3, TrackRules.Choose(Mockingjay(), 1, ["it", "fr"], null));
        // an Italian reader only: none
        Assert.Equal(-1, TrackRules.Choose(Mockingjay(), 1, ["it"], null));
    }

    [Fact]
    public void RememberedFullSubtitle_Kept_RememberedOffOrForced_TheRule()
    {
        Assert.Equal(4, TrackRules.Choose(Mockingjay(), 1, ["en"], 4)); // chose full English with English audio: kept
        Assert.Equal(-1, TrackRules.Choose(Mockingjay(), 1, ["en"], -1));
        List<MediaStream> french = [Audio(1, "fre"), .. Mockingjay().Where(s => s.Type == MediaStreamType.Subtitle)];
        Assert.Equal(2, TrackRules.Choose(french, 1, ["fr"], -1)); // "Off" still brings the forced lines
    }

    [Fact]
    public void ForcedFollowsTheAudioVariant()
    {
        // Mission: Impossible (LiHDL): FR VFF and FR VFQ audio, a forced and a full subtitle for each
        List<MediaStream> streams =
        [
            new() { Type = MediaStreamType.Audio, Index = 1, Language = "fre", Title = "FR VFF : AC3 5.1" },
            new() { Type = MediaStreamType.Audio, Index = 2, Language = "fre", Title = "FR VFQ : AC3 5.1" },
            Sub(4, "fre", forced: true, title: "FR VFF Forced : SRT"),
            Sub(5, "fre", title: "FR VFF Full : SRT"),
            Sub(6, "fre", forced: true, title: "FR VFQ Forced : SRT"),
            Sub(7, "fre", title: "FR VFQ Full : SRT"),
        ];
        Assert.Equal(4, TrackRules.Choose(streams, 1, ["fr"], null));
        Assert.Equal(6, TrackRules.Choose(streams, 2, ["fr"], null));
    }

    [Fact]
    public void NoUnderstoodLanguages_UpstreamStays() => Assert.Null(TrackRules.Choose(Mockingjay(), 1, [], null));

    [Fact]
    public void Representative_PlainThenTextThenDefaultThenStyledThenEmbedded()
    {
        var english = Mockingjay().Where(s => TrackRules.Code(s.Language) == "en").ToList();
        Assert.Equal(4, TrackRules.Representative(english)!.Index); // plain text, not SDH, not PGS
        Assert.Equal(5, TrackRules.Representative(english, hearingImpaired: true)!.Index); // the "[CC]" entry
        Assert.Equal(6, TrackRules.Representative([Sub(6, "eng", codec: "PGSSUB"), Sub(5, "eng", hi: true)])!.Index); // plain image before SDH text
        Assert.Equal(9, TrackRules.Representative([Sub(8, "eng"), Sub(9, "eng", isDefault: true)])!.Index);
        Assert.Equal(9, TrackRules.Representative([Sub(8, "eng"), Sub(9, "eng", codec: "ass")])!.Index);
        Assert.Equal(8, TrackRules.Representative([Sub(8, "eng"), Sub(7, "eng", external: true)])!.Index);
        Assert.Null(TrackRules.Representative([Sub(2, "fre", forced: true)]));
    }

    [Fact]
    public void LineCount_ShortTrackNextToAFullOne_IsForced()
    {
        // two English ASS tracks, neither flagged: "Signs & Songs" (40 lines) and the full one (900)
        List<MediaStream> streams = [Audio(1, "jpn"), Sub(2, "eng", codec: "ass", title: "Signs & Songs"), Sub(3, "eng", codec: "ass", title: "Full")];
        var forced = TrackRules.ForcedByLines(streams, new Dictionary<int, int> { [2] = 40, [3] = 900 });
        Assert.Equal([2], forced);
        Assert.Equal(3, TrackRules.Choose(streams, 1, ["en"], null, forced)); // Japanese audio, English reader: the full one
        Assert.Empty(TrackRules.ForcedByLines(streams, new Dictionary<int, int> { [2] = 700, [3] = 900 }));
        Assert.Empty(TrackRules.ForcedByLines(streams, new Dictionary<int, int> { [3] = 900 })); // one counted: nothing to compare
    }

    [Fact]
    public void Apply_MarksForcedAndSetsTheOnlyTopScore()
    {
        var source = new MediaSourceInfo { MediaStreams = Mockingjay(), DefaultAudioStreamIndex = 1, DefaultSubtitleStreamIndex = 4 };
        foreach (var s in source.MediaStreams)
        {
            s.Score = 5;
        }

        TrackChoice.MarkForced(source.MediaStreams, new HashSet<int>());
        Assert.True(source.MediaStreams.Single(s => s.Index == 2).IsForced);
        Assert.False(source.MediaStreams.Single(s => s.Index == 3).IsForced);
    }

    [Theory]
    [InlineData("1\n00:00:01,000 --> 00:00:02,000\nHi\n\n2\n00:00:03,000 --> 00:00:04,000\nThere\n", ".srt", 2)]
    [InlineData("[Events]\nFormat: Layer, Start\nDialogue: 0,0:00:01.00\nDialogue: 0,0:00:02.00\nComment: 0,x\n", ".ass", 2)]
    public async Task CountCues(string text, string extension, int expected)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + extension);
        await File.WriteAllTextAsync(path, text);
        try
        {
            Assert.Equal(expected, await CountSubtitleLinesTask.CountCuesAsync(path, default));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Candidates_OnlyEmbeddedTextOfALanguageWithSeveral()
    {
        var picked = CountSubtitleLinesTask.Candidates([.. Mockingjay(), Sub(7, "spa"), Sub(8, "fre", external: true)]);
        Assert.Equal([2, 3, 4, 5], picked.Select(s => s.Index).Order());
    }

    // Carrie (MULTI): French flagged default, the English original, its audio description
    private static List<MediaStream> Carrie() =>
    [
        new() { Type = MediaStreamType.Video, Index = 0 },
        new() { Type = MediaStreamType.Audio, Index = 1, Language = "fre", Title = "European", IsDefault = true },
        new() { Type = MediaStreamType.Audio, Index = 2, Language = "eng", Title = "VO" },
        new() { Type = MediaStreamType.Audio, Index = 3, Language = "eng", Title = "Descriptive (VO)" },
    ];

    [Fact]
    public void ChooseAudio_NotUnderstoodDefault_TheFirstUnderstoodLanguage()
    {
        Assert.Equal(2, TrackRules.ChooseAudio(Carrie(), 1, ["en", "id"]));
        Assert.Equal(2, TrackRules.ChooseAudio(Carrie(), null, ["en"]));
        Assert.Equal(4, TrackRules.ChooseAudio([.. Carrie().Where(s => s.Index != 2).Append(new() { Type = MediaStreamType.Audio, Index = 4, Language = "eng" })], 1, ["en"]));
    }

    [Fact]
    public void ChooseAudio_UnderstoodOrUnknown_KeepsUpstreams()
    {
        Assert.Null(TrackRules.ChooseAudio(Carrie(), 1, ["fr", "en"]));
        Assert.Null(TrackRules.ChooseAudio(Carrie(), 3, ["en"])); // chose the description: kept
        Assert.Null(TrackRules.ChooseAudio(Carrie(), 1, [])); // no languages set
        Assert.Null(TrackRules.ChooseAudio(Carrie(), 1, ["it"])); // no track they understand
        Assert.Null(TrackRules.ChooseAudio([Audio(1, "und"), Audio(2, "eng")], 1, ["en"]));
    }

    [Fact]
    public void ChooseAudio_OwnLanguageFirst()
        => Assert.Equal(2, TrackRules.ChooseAudio([Audio(1, "jpn"), Audio(2, "fre"), Audio(3, "eng")], 1, ["fr", "en", "fr"]));
}
