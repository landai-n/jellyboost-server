using System;

namespace Jellyboost.Data.Entities.Discover;

/// <summary>Who requested what through Discover, kept here as well as in jellyboost-grab, which records who asked only as a name.</summary>
public class DiscoverRequest
{
    /// <summary>Gets or sets the key: <c>"movie:123"</c> or <c>"tv:456"</c>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the Jellyfin user id.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Gets or sets the Jellyfin user name.</summary>
    public string? UserName { get; set; }

    /// <summary>Gets or sets when it was requested (UTC).</summary>
    public DateTime At { get; set; }

    /// <summary>Gets or sets the requested seasons, as a JSON array of numbers.</summary>
    public string Seasons { get; set; } = "[]";

    /// <summary>Gets or sets the last "search again" (UTC).</summary>
    public DateTime? SearchedAt { get; set; }
}
