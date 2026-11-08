using System;
using MediaBrowser.Model.Dto;

namespace Jellyboost.Abstractions;

/// <summary>Chooses the starting subtitle of a playback from what the person understands.</summary>
public interface ITrackChoice
{
    /// <summary>Marks the forced subtitles and sets <see cref="MediaSourceInfo.DefaultSubtitleStreamIndex"/> (and the scores that
    /// decide ties) for the person, once upstream chose the starting audio and subtitle.</summary>
    /// <param name="userId">The person watching.</param>
    /// <param name="itemId">The item played.</param>
    /// <param name="source">The media source, with upstream's choices.</param>
    /// <param name="rememberedSubtitle">Whether upstream's subtitle is the person's remembered choice for this item.</param>
    void Apply(Guid userId, Guid itemId, MediaSourceInfo source, bool rememberedSubtitle);
}

/// <summary>
/// Static entry point used by the Jellyboost hook in upstream's <c>MediaSourceManager.SetDefaultAudioAndSubtitleStreamIndices</c>
/// (the one place every app's playback goes through): forced subtitles come on by themselves when the person understands the
/// audio, full subtitles in their language when they don't. Jellyboost.Languages sets <see cref="Current"/> at startup; without
/// it, and for people with no understood languages, upstream's choice stays.
/// </summary>
public static class TrackChoiceGate
{
    /// <summary>Gets or sets the choice; null while Jellyboost.Languages is not running.</summary>
    public static ITrackChoice? Current { get; set; }

    /// <summary>Applies the choice. Never throws: upstream's choice is always a fine answer.</summary>
    /// <param name="userId">The person watching.</param>
    /// <param name="itemId">The item played.</param>
    /// <param name="source">The media source.</param>
    /// <param name="rememberedSubtitle">Whether the subtitle upstream set is the person's remembered choice.</param>
    public static void Apply(Guid userId, Guid itemId, MediaSourceInfo source, bool rememberedSubtitle)
    {
        if (Current is not { } choice)
        {
            return;
        }

        try
        {
            choice.Apply(userId, itemId, source, rememberedSubtitle);
        }
        catch (Exception)
        {
            // upstream's choice stays
        }
    }
}
