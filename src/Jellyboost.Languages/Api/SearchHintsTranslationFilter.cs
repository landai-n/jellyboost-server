using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyboost.Languages.Api;

/// <summary>
/// <c>/Search/Hints</c> builds its hints from the items, without <c>IDtoService</c>: this filter puts the names (<c>Name</c>,
/// <c>Series</c>) in the metadata language of the person the search ran for (<c>userId</c>, else the caller), as the item
/// responses have them. The search itself already matches that language (<see cref="TranslatingItemRepository"/>).
/// Registered as a global MVC filter, so the upstream controller is not touched; every other response passes through.
/// </summary>
public sealed class SearchHintsTranslationFilter : IAsyncResultFilter
{
    private readonly TranslatedNames _names;
    private readonly ILibraryManager _library;

    /// <summary>Initializes a new instance of the <see cref="SearchHintsTranslationFilter"/> class.</summary>
    /// <param name="names">The translated names.</param>
    /// <param name="library">The library manager.</param>
    public SearchHintsTranslationFilter(TranslatedNames names, ILibraryManager library)
    {
        _names = names;
        _library = library;
    }

    /// <inheritdoc />
    public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (context.Result is ObjectResult { Value: SearchHintResult result }
            && UserOf(context.HttpContext) is { } userId
            && _names.LanguageOf(userId) is { } language)
        {
            Translate(result.SearchHints, language);
        }

        return next();
    }

    /// <summary>Gets the person the search ran for, as <c>SearchController</c> picks them.</summary>
    private static Guid? UserOf(HttpContext http)
    {
        if (Guid.TryParse(http.Request.Query["userId"].ToString(), out var queried) && queried != Guid.Empty)
        {
            return queried;
        }

        return Guid.TryParse(http.User.FindFirst("Jellyfin-UserId")?.Value, out var caller) ? caller : null;
    }

    private void Translate(IReadOnlyList<SearchHint> hints, string language)
    {
        foreach (var hint in hints)
        {
            if (_library.GetItemById(hint.Id) is not { } item)
            {
                continue;
            }

            if (_names.Name(item, language) is { } name)
            {
                hint.Name = name;
            }

            if (hint.Series is not null && item is IHasSeries { SeriesId: var seriesId } && _names.Name(seriesId, language) is { } series)
            {
                hint.Series = series;
            }
        }
    }
}
