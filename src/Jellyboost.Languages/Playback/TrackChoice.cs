using Jellyboost.Abstractions;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;

namespace Jellyboost.Languages.Playback;

/// <summary>
/// The starting audio and subtitle of every playback, in every app (<see cref="TrackChoiceGate"/>): the audio in a language the
/// person understands (<see cref="TrackRules.ChooseAudio"/>), then subtitles that carry only the foreign
/// lines are marked forced (by flag, title or line count), then <see cref="TrackRules.Choose"/> picks for the person watching.
/// </summary>
public sealed class TrackChoice : ITrackChoice
{
    private readonly UserLanguageStore _users;
    private readonly SubtitleLines _lines;

    /// <summary>Initializes a new instance of the <see cref="TrackChoice"/> class.</summary>
    /// <param name="users">The languages people understand.</param>
    /// <param name="lines">The subtitle line counts.</param>
    public TrackChoice(UserLanguageStore users, SubtitleLines lines)
    {
        _users = users;
        _lines = lines;
    }

    /// <inheritdoc />
    public void Apply(Guid userId, Guid itemId, MediaSourceInfo source, bool rememberedSubtitle)
    {
        var streams = source.MediaStreams;
        if (streams is null)
        {
            return;
        }

        // the audio first: the subtitle depends on it
        var person = _users.Get(userId);
        string[] listens = person.MetadataLanguage is { } own ? [own, .. person.Understood] : [.. person.Understood];
        if (TrackRules.ChooseAudio(streams, source.DefaultAudioStreamIndex, listens) is { } audio)
        {
            source.DefaultAudioStreamIndex = audio;
        }

        if (!streams.Any(s => s.Type == MediaStreamType.Subtitle))
        {
            return;
        }

        var forced = TrackRules.ForcedByLines(streams, itemId == Guid.Empty ? new Dictionary<int, int>() : _lines.Get(itemId));
        MarkForced(streams, forced);

        var understood = person.Understood;
        var chosen = TrackRules.Choose(streams, source.DefaultAudioStreamIndex, understood, rememberedSubtitle ? source.DefaultSubtitleStreamIndex : null, forced);
        if (chosen is not { } index)
        {
            return;
        }

        source.DefaultSubtitleStreamIndex = index;

        // StreamBuilder keeps the default unless several subtitles share the top score: the chosen one alone has one
        foreach (var s in streams.Where(s => s.Type == MediaStreamType.Subtitle))
        {
            s.Score = s.Index == index ? 1 : null;
        }
    }

    /// <summary>Flags as forced the subtitles that are, so every app (and its menu) treats them so.</summary>
    /// <param name="streams">The streams.</param>
    /// <param name="forcedByLines">The indexes the line count found forced.</param>
    internal static void MarkForced(IEnumerable<MediaStream> streams, IReadOnlySet<int> forcedByLines)
    {
        foreach (var s in streams.Where(s => s.Type == MediaStreamType.Subtitle && !s.IsForced && TrackRules.IsForced(s, forcedByLines)))
        {
            s.IsForced = true;
        }
    }
}

/// <summary>Opens <see cref="TrackChoiceGate"/> while the server runs.</summary>
public sealed class TrackChoiceService : IHostedService
{
    private readonly TrackChoice _choice;

    /// <summary>Initializes a new instance of the <see cref="TrackChoiceService"/> class.</summary>
    /// <param name="choice">The choice.</param>
    public TrackChoiceService(TrackChoice choice)
    {
        _choice = choice;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        TrackChoiceGate.Current = _choice;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        TrackChoiceGate.Current = null;
        return Task.CompletedTask;
    }
}
