using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// How many lines one embedded text subtitle of a video has, counted once (<c>Jellyboost.Languages.Playback</c>): next to a
/// fuller track of the same language, a short one carries only the foreign lines, however it is flagged or titled.
/// </summary>
public class SubtitleLineCount
{
    /// <summary>Gets or sets the video item.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the subtitle's stream index in the file.</summary>
    public int StreamIndex { get; set; }

    /// <summary>Gets or sets the number of lines (cues).</summary>
    public int Lines { get; set; }

    /// <summary>Gets or sets the file's modification date when it was counted (UTC): a newer file is counted again.</summary>
    public DateTime FileModified { get; set; }

    /// <summary>Gets or sets when it was counted (UTC).</summary>
    public DateTime CountedAt { get; set; }
}
