using System;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyboost.Abstractions;

/// <summary>Shared helper for the hooks that read a media source's files by path (subtitles, attachments, streams).</summary>
public static class ArchivePaths
{
    /// <summary>
    /// Replaces the paths of a media source, and of its external streams (subtitles), with the ones served right now according
    /// to the inventory. Call it on the request-local media source before reading any file of it, so a path cached by a client or
    /// stored before a tier change never decides which disk is read. A no-op while archiving is off.
    /// </summary>
    /// <param name="mediaSource">The media source of this request.</param>
    /// <param name="subtitleStream">An extra stream that is not part of the media source's list, if any.</param>
    public static void Resolve(MediaSourceInfo mediaSource, MediaStream? subtitleStream = null)
    {
        if (!ArchiveGate.Current.IsEnabled)
        {
            return;
        }

        if (!string.IsNullOrEmpty(mediaSource.Path) && Guid.TryParse(mediaSource.Id, out var id))
        {
            mediaSource.Path = ArchiveGate.ResolveServingPath(id, mediaSource.Path);
        }

        if (mediaSource.MediaStreams is not null)
        {
            foreach (var stream in mediaSource.MediaStreams)
            {
                ResolveStream(stream);
            }
        }

        if (subtitleStream is not null)
        {
            ResolveStream(subtitleStream);
        }
    }

    private static void ResolveStream(MediaStream stream)
    {
        if (stream.IsExternal && !string.IsNullOrEmpty(stream.Path))
        {
            stream.Path = ArchiveGate.ResolveFilePath(stream.Path);
        }
    }
}
