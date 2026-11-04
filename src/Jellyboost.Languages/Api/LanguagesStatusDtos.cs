namespace Jellyboost.Languages.Api;

/// <summary>Where the translations stand, for the administrator (Dashboard → Jellyboost → Languages).</summary>
public class JellyboostLanguagesStatus
{
    /// <summary>Gets or sets the household languages (the ones the Releases tiers look for).</summary>
    public IReadOnlyList<string> HouseholdLanguages { get; set; } = [];

    /// <summary>Gets or sets the metadata languages of the libraries and the server.</summary>
    public IReadOnlyList<string> LibraryLanguages { get; set; } = [];

    /// <summary>Gets or sets one entry per metadata language somebody reads (the wanted languages).</summary>
    public IReadOnlyList<JellyboostLanguageStatus> Languages { get; set; } = [];

    /// <summary>Gets or sets the understood languages that are not household languages, with who ticked them.</summary>
    public IReadOnlyList<JellyboostUnderstoodLanguage> OtherUnderstoodLanguages { get; set; } = [];

    /// <summary>Gets or sets the "Fetch metadata translations" task.</summary>
    public JellyboostTranslationTaskState Task { get; set; } = new();
}

/// <summary>One wanted metadata language.</summary>
public class JellyboostLanguageStatus
{
    /// <summary>Gets or sets the language (<c>en</c>, <c>pt-BR</c>).</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets the number of people who read it.</summary>
    public int Users { get; set; }

    /// <summary>Gets or sets the names of the people who read it.</summary>
    public IReadOnlyList<string> UserNames { get; set; } = [];

    /// <summary>Gets or sets the items with text from TMDB in that language (episodes included).</summary>
    public int TranslatedItems { get; set; }

    /// <summary>Gets or sets the movies, series, seasons and collections with a TMDB id not fetched yet in that language (outside its own libraries).</summary>
    public int MissingItems { get; set; }

    /// <summary>Gets or sets when TMDB was last asked for that language (UTC), or null.</summary>
    public DateTime? LastFetchedAt { get; set; }

    /// <summary>Gets or sets when TMDB's genre lists were fetched in that language (UTC), or null.</summary>
    public DateTime? GenresFetchedAt { get; set; }
}

/// <summary>A language people understand that no tier looks for yet.</summary>
public class JellyboostUnderstoodLanguage
{
    /// <summary>Gets or sets the language.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets the names of the people who ticked it.</summary>
    public IReadOnlyList<string> UserNames { get; set; } = [];
}

/// <summary>The state of the "Fetch metadata translations" task.</summary>
public class JellyboostTranslationTaskState
{
    /// <summary>Gets or sets <c>Idle</c>, <c>Cancelling</c> or <c>Running</c>.</summary>
    public string State { get; set; } = "Idle";

    /// <summary>Gets or sets the progress of a running task, 0–100.</summary>
    public double? Progress { get; set; }

    /// <summary>Gets or sets when the last run ended (UTC), or null when it never ran.</summary>
    public DateTime? LastRunEnd { get; set; }

    /// <summary>Gets or sets how the last run ended (<c>Completed</c>, <c>Failed</c>, ...), or null.</summary>
    public string? LastRunStatus { get; set; }
}
