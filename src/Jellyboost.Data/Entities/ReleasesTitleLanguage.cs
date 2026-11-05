using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// The original language of a title as jellyboost-grab says it, cached so it is asked once per title. Only answers are
/// stored (a title it did not know is not). Entries written when Radarr and Sonarr were asked have keys of another shape
/// (<c>radarr:tmdb:603</c>) and are never read again.
/// </summary>
public class ReleasesTitleLanguage
{
    /// <summary>Gets or sets the key: the kind and the TMDB id, for example <c>movie:tmdb:603</c>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the language as jellyboost-grab spells it (a tier language key, for example french); empty when it does not say.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets when jellyboost-grab was asked (UTC).</summary>
    public DateTime CheckedAt { get; set; }
}
