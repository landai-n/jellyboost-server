using System;

namespace Jellyboost.Data.Entities;

/// <summary>
/// The languages of one person: the one they read metadata in (titles, overviews, sorting, search) and the ones they
/// understand (which audio and subtitle languages are acceptable on a copy). No row means the library language and nothing
/// declared. The interface language stays in the browser; these live on the server, so every client gets them.
/// </summary>
public class UserLanguage
{
    /// <summary>Gets or sets the user.</summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Gets or sets the metadata language, as a culture's two-letter code (<c>en</c>) or a tag with a region (<c>pt-BR</c>);
    /// null for the library language.
    /// </summary>
    public string? MetadataLanguage { get; set; }

    /// <summary>Gets or sets the languages the person understands, comma-separated two-letter codes (<c>fr,en</c>); empty when none were given.</summary>
    public string UnderstoodLanguages { get; set; } = string.Empty;

    /// <summary>Gets or sets when it was last changed (UTC).</summary>
    public DateTime UpdatedAt { get; set; }
}
