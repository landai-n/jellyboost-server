using Jellyboost.Abstractions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyboost.Languages;

/// <summary>
/// The name of one item in a reader's language, for the responses built without <c>IDtoService</c> (search hints, Prune
/// notices): TMDB's translated title, else "Season N" in that language for a season Jellyfin named itself, else a genre's TMDB
/// name.
/// </summary>
public sealed class TranslatedNames : IUserItemNames
{
    private readonly UserLanguageStore _users;
    private readonly TranslationIndex _index;
    private readonly GenreIndex _genres;
    private readonly SeasonNames _seasons;
    private readonly ILibraryManager _library;

    /// <summary>Initializes a new instance of the <see cref="TranslatedNames"/> class.</summary>
    /// <param name="users">The languages people read.</param>
    /// <param name="index">The translations.</param>
    /// <param name="genres">The genre names.</param>
    /// <param name="seasons">The generated season names.</param>
    /// <param name="library">The library manager.</param>
    public TranslatedNames(UserLanguageStore users, TranslationIndex index, GenreIndex genres, SeasonNames seasons, ILibraryManager library)
    {
        _users = users;
        _index = index;
        _genres = genres;
        _seasons = seasons;
        _library = library;
    }

    /// <summary>Gets the language a person reads metadata in.</summary>
    /// <param name="userId">The user.</param>
    /// <returns>The language, or null for the library language.</returns>
    public string? LanguageOf(Guid userId) => _users.GetMetadataLanguage(userId);

    /// <summary>Gets the name of an item in a language.</summary>
    /// <param name="item">The item.</param>
    /// <param name="language">The language.</param>
    /// <returns>The name, or null when the library text already is in that language or nothing is translated.</returns>
    public string? Name(BaseItem item, string language)
    {
        if (item is Genre)
        {
            return _genres.Translate(item.Name, language, null, item.GetPreferredMetadataLanguage());
        }

        if (LanguageTags.SameLanguage(language, item.GetPreferredMetadataLanguage()))
        {
            return null;
        }

        return _index.Get(language, item.Id)?.Name
            ?? (item is Season ? _seasons.Translate(item.Name, item.IndexNumber, language) : null);
    }

    /// <summary>Gets the name of an item by id in a language.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="language">The language.</param>
    /// <returns>The name, or null (see <see cref="Name(BaseItem, string)"/>, or the item is gone).</returns>
    public string? Name(Guid itemId, string language)
        => itemId == Guid.Empty || _library.GetItemById(itemId) is not { } item ? null : Name(item, language);

    /// <inheritdoc />
    public string? GetName(Guid userId, Guid itemId) => LanguageOf(userId) is { } language ? Name(itemId, language) : null;
}
