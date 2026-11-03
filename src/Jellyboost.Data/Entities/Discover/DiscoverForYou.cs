using System;

namespace Jellyboost.Data.Entities.Discover;

/// <summary>A user's last "Recommended for you" list, and the watch history it was computed from.</summary>
public class DiscoverForYou
{
    /// <summary>Gets or sets the key: <c>"user:type:owned:locale"</c>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets when it was computed (UTC).</summary>
    public DateTime At { get; set; }

    /// <summary>Gets or sets the watch-history signature.</summary>
    public string Signature { get; set; } = string.Empty;

    /// <summary>Gets or sets the list (a <c>RowPage</c>) as JSON.</summary>
    public string PageJson { get; set; } = "{}";
}
