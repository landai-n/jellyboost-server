using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// A request to delete a file on LTS (a replaced file, a drained source). Deletes are batched by the mover and run only
/// when the archive disk is already awake, so they are recorded here instead of being run at once.
/// </summary>
public class LtsDeleteRequest
{
    /// <summary>Gets or sets the request id.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the file the request came from, if known.</summary>
    public Guid? FileId { get; set; }

    /// <summary>Gets or sets the LTS path to delete.</summary>
    public string LtsPath { get; set; } = string.Empty;

    /// <summary>Gets or sets why, for instance <c>replaced</c> or <c>drained</c>.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Gets or sets the size in bytes, for the admin overview.</summary>
    public long Bytes { get; set; }

    /// <summary>Gets or sets when the request was made (UTC).</summary>
    public DateTime RequestedAt { get; set; }
}
