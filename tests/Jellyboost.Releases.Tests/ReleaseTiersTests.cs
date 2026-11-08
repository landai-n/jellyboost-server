using Jellyboost.Releases.Tiers;
using Xunit;

namespace Jellyboost.Releases.Tests;

/// <summary>Mirrors nas/arr-releases/test/test_tiers.py (measure, covers, effective, lang_key, stream parsing).</summary>
public sealed class ReleaseTiersTests
{
    private static int T(string[] audio, string[] subs, string orig = "English") => ReleaseTiers.Measure(new TierStreams(audio, subs), orig).Value;

    [Fact]
    public void StandardLadder()
    {
        Assert.Equal(1, T(["english", "french"], ["english", "french"]));
        Assert.Equal(2, T(["english", "french"], ["english"]));
        Assert.Equal(3, T(["english"], ["english", "french"]));
        Assert.Equal(4, T(["english"], ["english"]));
    }

    [Fact]
    public void StandardLastTierAndFloor()
    {
        Assert.Equal(ReleaseTiers.Last, T(["english", "french"], ["french"])); // English audio, no English subs
        Assert.Equal(ReleaseTiers.Last, T(["english"], []));
        Assert.Equal(ReleaseTiers.Last, T(["korean", "english"], [], "Korean")); // English dub, no subs
        Assert.Equal(ReleaseTiers.Floor, T(["french"], ["english", "french"])); // no original audio
        Assert.Equal(ReleaseTiers.Floor, T(["korean", "french"], ["french"], "Korean")); // no EN subs nor EN audio
    }

    [Fact]
    public void OtherOriginalLanguage()
    {
        Assert.Equal(2, T(["korean", "french"], ["english"], "Korean"));
        Assert.Equal(ReleaseTiers.Last, T(["english"], ["english"], "Japanese")); // English dub only
        Assert.Equal(ReleaseTiers.Floor, T(["french"], ["english"], "Japanese")); // French dub only
    }

    [Fact]
    public void UndefinedAudio()
    {
        Assert.Equal(4, T(["und"], ["english"])); // a single und track counts as the original
        Assert.Equal(ReleaseTiers.Floor, T(["und", "french"], ["english"]));
        Assert.Equal(ReleaseTiers.Last, T(["und"], []));
    }

    [Fact]
    public void FrenchLadder()
    {
        Assert.Equal(1, T(["french"], ["english", "french"], "French"));
        Assert.Equal(2, T(["french"], ["english"], "French"));
        Assert.Equal(3, T(["french"], ["french"], "French"));
        Assert.Equal(4, T(["french"], [], "French"));
        Assert.Equal(ReleaseTiers.Floor, T(["english"], ["english", "french"], "French"));
        Assert.Equal(4, T(["und"], [], "French"));
    }

    [Fact]
    public void UnknownOriginalLanguage_AnyAudioIsTheOriginal()
    {
        foreach (var unknown in new string?[] { null, string.Empty, "und", "Unknown" })
        {
            Assert.Equal(ReleaseTiers.Standard, ReleaseTiers.Measure(new TierStreams(["japanese"], ["english"]), unknown).Ladder);
            Assert.Equal(4, ReleaseTiers.Measure(new TierStreams(["japanese"], ["english"]), unknown).Value);
            Assert.Equal(2, ReleaseTiers.Measure(new TierStreams(["japanese", "french"], ["english"]), unknown).Value);
            Assert.Equal(ReleaseTiers.Floor, ReleaseTiers.Measure(new TierStreams([], ["english"]), unknown).Value); // no audio at all
        }
    }

    [Fact]
    public void MeasureReportsTheFeatures()
    {
        var standard = ReleaseTiers.Measure(new TierStreams(["english", "french"], ["english"]), "English");
        Assert.Equal(new MeasuredTier(2, "standard", true, true, true, false), standard);
        var french = ReleaseTiers.Measure(new TierStreams(["french"], ["french"]), "French");
        Assert.Equal(new MeasuredTier(3, "french", true, true, false, true), french);
        Assert.False(standard.IsFloor);
        Assert.True(ReleaseTiers.Measure(new TierStreams(["french"], []), "English").IsFloor);
    }

    private static string[] Cov(string[] audio, string[] subs, string? orig = "English") => [.. ReleaseTiers.Covers(new TierStreams(audio, subs), orig)];

    [Fact]
    public void Covers_AudioOrSubsServeALanguage()
    {
        Assert.Equal(["french", "english"], Cov(["english", "french"], ["english", "french"])); // T1
        Assert.Equal(["french", "english"], Cov(["english"], ["english", "french"])); // T3: French by subs
        Assert.Equal(["english"], Cov(["english"], ["english"])); // T4: nothing for French
        Assert.Equal(["french", "english"], Cov(["english", "french"], [])); // T5 with French audio
        Assert.Equal(["french"], Cov(["korean"], ["french"], "Korean"));
        Assert.Empty(Cov(["korean"], ["german"], "Korean"));
    }

    [Fact]
    public void Covers_LoneUndefinedAudioIsTheOriginal()
    {
        Assert.Equal(["english"], Cov(["und"], []));
        Assert.Equal(["french"], Cov(["und"], [], "French"));
        Assert.Empty(Cov(["und"], [], "Korean"));
        Assert.Empty(Cov(["und", "korean"], [])); // not a lone track
        Assert.Empty(Cov(["und"], [], null));
    }

    [Fact]
    public void Lost_T5WithFrenchToT4LosesFrench()
    {
        var t5 = new TierStreams(["english", "french"], []);
        var t4 = new TierStreams(["english"], ["english"]);
        Assert.Equal(ReleaseTiers.Last, ReleaseTiers.Measure(t5, "English").Value);
        Assert.Equal(4, ReleaseTiers.Measure(t4, "English").Value);
        Assert.Equal(["french"], ReleaseTiers.Lost(t5, t4, "English"));
        Assert.Empty(ReleaseTiers.Lost(t4, t5, "English"));
    }

    [Fact]
    public void Lost_OtherUpgradesLoseNothing()
    {
        Assert.Empty(ReleaseTiers.Lost(new TierStreams(["english"], ["english", "french"]), new TierStreams(["english", "french"], ["english"]), "English"));
        Assert.Empty(ReleaseTiers.Lost(new TierStreams(["french"], []), new TierStreams(["french"], ["english"]), "French"));
        Assert.Equal(["english"], ReleaseTiers.Lost(new TierStreams(["und"], ["english"]), new TierStreams(["french"], []), "English"));
    }

    [Theory]
    [InlineData(3, "standard", "none", 1)]
    [InlineData(4, "standard", "none", 2)]
    [InlineData(5, "standard", "none", 3)]
    [InlineData(6, "standard", "none", 6)]
    [InlineData(3, "standard", "unknown", 3)]
    [InlineData(3, "standard", "yes", 3)]
    [InlineData(3, "standard", null, 3)]
    [InlineData(3, "french", "none", 3)]
    public void Effective(int tier, string ladder, string? dub, int expected)
        => Assert.Equal(expected, ReleaseTiers.Effective(tier, ladder, dub));

    [Fact]
    public void Effective_OfAnUnknownTierIsUnknown() => Assert.Null(ReleaseTiers.Effective(null, "standard", "none"));

    [Theory]
    [InlineData("English", "english")]
    [InlineData("eng", "english")]
    [InlineData("en", "english")]
    [InlineData(" FRA ", "french")]
    [InlineData("fre", "french")]
    [InlineData("Français", "french")]
    [InlineData("francais", "french")]
    [InlineData("VFF", "french")]
    [InlineData("TrueFrench", "french")]
    [InlineData("jpn", "japanese")]
    [InlineData("Spanish (Latino)", "spanish (latino)")]
    [InlineData("spa", "spanish")]
    [InlineData("zho", "chinese")]
    [InlineData("nob", "norwegian")]
    [InlineData(null, "und")]
    [InlineData("und", "und")]
    [InlineData("mul", "und")]
    [InlineData("zxx", "und")]
    [InlineData("Klingon", "klingon")]
    public void LangKey(string? name, string expected) => Assert.Equal(expected, ReleaseTiers.LangKey(name));

    [Theory]
    [InlineData("French", "french")]
    [InlineData("fra", "french")]
    [InlineData("English", "standard")]
    [InlineData(null, "standard")]
    public void LadderOf(string? language, string expected)
        => Assert.Equal(expected == "french" ? ReleaseTiers.French : ReleaseTiers.Standard, ReleaseTiers.LadderOf(language));

    [Fact]
    public void StreamLanguages_FollowFfprobe()
    {
        // streams_from_ffprobe: the language tag first, the title only when the tag is undefined
        Assert.Equal("english", ReleaseTiers.StreamLang("eng", null));
        Assert.Equal("french", ReleaseTiers.StreamLang("fra", null));
        Assert.Equal("english", ReleaseTiers.StreamLang("und", "English SDH"));
        Assert.Equal("french", ReleaseTiers.StreamLang("fre", "Forced"));
        Assert.Equal("und", ReleaseTiers.StreamLang(null, null));
        Assert.Equal("french", ReleaseTiers.StreamLang(null, "VOSTFR"));
        Assert.Equal("french", ReleaseTiers.StreamLang(string.Empty, "Français"));
        Assert.Equal("english", ReleaseTiers.StreamLang("und", "eng"));
        Assert.Equal("und", ReleaseTiers.StreamLang("und", "Commentary"));
        Assert.Equal("japanese", ReleaseTiers.StreamLang("jpn", "English"));
    }

    [Theory]
    [InlineData(true, null, true)] // The Substance: the English subtitle is flagged forced
    [InlineData(false, "FR Forced : SRT", true)]
    [InlineData(false, "Forcés", true)]
    [InlineData(false, "ENG Full : SRT", false)]
    [InlineData(false, null, false)]
    public void IsForced_FlagOrTitle(bool flag, string? title, bool expected)
        => Assert.Equal(expected, ReleaseTiers.IsForced(flag, title));

    [Fact]
    public void Label()
    {
        Assert.Equal("unknown", ReleaseTiers.Label(null));
        Assert.Equal("T3", ReleaseTiers.Label(3));
        Assert.Equal("below floor", ReleaseTiers.Label(ReleaseTiers.Floor));
    }

    [Theory]
    [InlineData("English", "en")]
    [InlineData("ind", "id")]
    [InlineData("indonesian", "id")]
    [InlineData("français", "fr")]
    [InlineData("Portuguese (Brazil)", "pt")]
    [InlineData("klingon", null)]
    [InlineData("und", null)]
    [InlineData(null, null)]
    public void IsoCode(string? name, string? expected)
        => Assert.Equal(expected, ReleaseTiers.IsoCode(name));
}
