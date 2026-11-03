using System;

namespace Jellyboost.Data.Entities;

/// <summary>Records that a one-time import (for instance from a standalone plugin) has been done, so it never runs twice.</summary>
public class ImportMarker
{
    /// <summary>Gets or sets the import key, for instance <c>discoverr-plugin</c>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets when the import was done (UTC).</summary>
    public DateTime At { get; set; }

    /// <summary>Gets or sets a human-readable summary of what was imported.</summary>
    public string Details { get; set; } = string.Empty;
}
