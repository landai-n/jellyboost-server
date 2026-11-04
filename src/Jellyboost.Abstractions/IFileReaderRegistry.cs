using System;

namespace Jellyboost.Abstractions;

/// <summary>What is reading a media file.</summary>
public enum ArchiveReaderKind
{
    /// <summary>A static (direct play) stream or an HLS segment request.</summary>
    Stream,

    /// <summary>An offline download or raw file request.</summary>
    Download,

    /// <summary>A transcode job (ffmpeg holds the input open for its whole life).</summary>
    Transcode,

    /// <summary>A short extraction (subtitle, attachment); held by a timed lease rather than by a request lifetime.</summary>
    Extraction,
}

/// <summary>
/// Counts who is reading a media file, so the mover keeps the old copy of a file until its readers are gone. Upstream code
/// only ever acquires and disposes; counting and sweeping live in <c>Jellyboost.Archive</c>.
/// </summary>
public interface IFileReaderRegistry
{
    /// <summary>Registers a reader of a file path (the path actually opened). Dispose the result when the reader is done.</summary>
    /// <param name="path">The path being read.</param>
    /// <param name="kind">What reads it.</param>
    /// <param name="lease">When set, the reader expires by itself after this time (for extractions that have no end hook).</param>
    /// <returns>The scope to dispose.</returns>
    IDisposable Acquire(string path, ArchiveReaderKind kind, TimeSpan? lease = null);
}

/// <summary>Reports activity the archive reacts to (prewarm of an archived item when its details are opened).</summary>
public interface IArchiveActivity
{
    /// <summary>An item's details were requested by a user. Must return quickly and never throw.</summary>
    /// <param name="itemId">The item (movie, episode, season, series).</param>
    /// <param name="userId">The requesting user.</param>
    void OnItemDetails(Guid itemId, Guid userId);
}

/// <summary>Reports that a user is about to play intros (pre-rolls) before an item, so the server can warm the item up meanwhile.</summary>
public interface IPrerollActivity
{
    /// <summary>The intros of an item were served (non-empty). Must return quickly and never throw.</summary>
    /// <param name="itemId">The item that plays after the intros.</param>
    /// <param name="userId">The requesting user.</param>
    /// <param name="introIds">The ids of the intro items that will play first.</param>
    void OnIntrosServed(Guid itemId, Guid userId, System.Collections.Generic.IReadOnlyList<Guid> introIds);
}

/// <summary>Registry used while the archive is off: nothing is tracked.</summary>
public sealed class NullFileReaderRegistry : IFileReaderRegistry
{
    /// <summary>Gets the shared instance.</summary>
    public static readonly NullFileReaderRegistry Instance = new();

    /// <inheritdoc />
    public IDisposable Acquire(string path, ArchiveReaderKind kind, TimeSpan? lease = null) => NoopScope.Instance;

    internal sealed class NoopScope : IDisposable
    {
        public static readonly NoopScope Instance = new();

        public void Dispose()
        {
        }
    }
}
