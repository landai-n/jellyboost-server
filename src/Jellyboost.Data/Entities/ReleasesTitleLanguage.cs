using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// The original language of a title as Radarr or Sonarr says it, cached so the arr is asked once per title. Only answers are
/// stored (a title the arr did not know is not).
/// </summary>
public class ReleasesTitleLanguage
{
    /// <summary>Gets or sets the key: the app and the provider id, for example <c>radarr:tmdb:603</c>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the language name as the arr spells it (for example French); empty when the arr does not say.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets when the arr was asked (UTC).</summary>
    public DateTime CheckedAt { get; set; }
}
