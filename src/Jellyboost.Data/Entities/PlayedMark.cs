using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// A "mark as played" a user did by hand. Jellyfin stamps those with <c>LastPlayedDate = now</c>, which makes them look like
/// a real play to anything that reads the date (the archive policy). The mark remembers what the date was before it, so the
/// real last play can still be told. A mark is only valid while the user data still holds <see cref="MarkedAt"/>; a later
/// real play changes the date and the mark is stale.
/// </summary>
public class PlayedMark
{
    /// <summary>Gets or sets the user.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the item.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the <c>LastPlayedDate</c> the mark wrote (UTC).</summary>
    public DateTime MarkedAt { get; set; }

    /// <summary>Gets or sets the real last play before the mark (UTC), or <c>null</c> when unknown or never played.</summary>
    public DateTime? PreviousLastPlayedDate { get; set; }
}
