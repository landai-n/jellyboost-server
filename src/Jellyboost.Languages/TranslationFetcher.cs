using System.Globalization;
using System.Text.RegularExpressions;
using Jellyboost.Data.Entities;
using Jellyboost.Languages.Images;
using Jellyboost.Languages.Tmdb;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyboost.Languages;

/// <summary>
/// Asks TMDB for the wanted languages of one item and saves them. Movies, series and collections (BoxSets): one call returns
/// every language. Seasons: one call per language returns the season and all its episodes; an episode is fetched through its
/// season.
/// </summary>
public sealed partial class TranslationFetcher
{
    /// <summary>A translation older than this is fetched again by the nightly task.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(90);

    private readonly ITmdbTranslationSource _tmdb;
    private readonly TranslationIndex _index;
    private readonly ILibraryManager _library;
    private readonly IServerConfigurationManager _config;
    private readonly LanguageImageFetcher _images;

    /// <summary>Initializes a new instance of the <see cref="TranslationFetcher"/> class.</summary>
    /// <param name="tmdb">The TMDB source.</param>
    /// <param name="index">The translations.</param>
    /// <param name="library">The library manager (episodes of a season).</param>
    /// <param name="config">The server configuration (sort rules, metadata country).</param>
    /// <param name="images">The images in other languages, fetched along with the text.</param>
    public TranslationFetcher(ITmdbTranslationSource tmdb, TranslationIndex index, ILibraryManager library, IServerConfigurationManager config, LanguageImageFetcher images)
    {
        _images = images;
        _tmdb = tmdb;
        _index = index;
        _library = library;
        _config = config;
    }

    /// <summary>The kinds of item the nightly task fetches (episodes come with their season).</summary>
    public static readonly BaseItemKind[] TargetKinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.BoxSet];

    /// <summary>Gets the item a fetch of <paramref name="item"/> goes through: the season of an episode, the item itself otherwise; null when it has nothing to translate.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The movie, series, season or collection to fetch, or null.</returns>
    public static BaseItem? FetchTarget(BaseItem item) => item switch
    {
        Movie or Series or Season or BoxSet => item,
        Episode episode => episode.Season,
        _ => null,
    };

    /// <summary>Gets a value indicating whether TMDB can be asked about an item: it has a TMDB id (a season: its series has one, and it has a number).</summary>
    /// <param name="item">A movie, series, season or collection.</param>
    /// <returns>True when it can be fetched.</returns>
    public static bool CanFetch(BaseItem item) => item is Season season
        ? season.IndexNumber is not null && TmdbId(season.Series) is not null
        : TmdbId(item) is not null;

    /// <summary>Gets the languages an item still needs: wanted, not its library's, and never fetched or older than <paramref name="maxAge"/>.</summary>
    /// <param name="item">A movie, series or season.</param>
    /// <param name="wanted">The wanted languages.</param>
    /// <param name="maxAge">How old a fetch may be.</param>
    /// <returns>The languages to fetch.</returns>
    public IReadOnlyList<string> Missing(BaseItem item, IReadOnlyList<string> wanted, TimeSpan maxAge)
    {
        var library = item.GetPreferredMetadataLanguage();
        var since = DateTime.UtcNow - maxAge;
        return wanted
            .Where(l => !LanguageTags.SameLanguage(l, library))
            .Where(l => _index.Get(l, item.Id) is not { } row || row.FetchedAt < since || _images.IsMissing(item, l, since))
            .ToArray();
    }

    /// <summary>Fetches and saves languages of a movie, a series, a collection or a season (with its episodes).</summary>
    /// <param name="item">The item, see <see cref="FetchTarget"/>.</param>
    /// <param name="languages">The languages, see <see cref="Missing"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of rows saved; 0 when the item has no TMDB id.</returns>
    public async Task<int> FetchAsync(BaseItem item, IReadOnlyList<string> languages, CancellationToken ct)
    {
        if (languages.Count == 0)
        {
            return 0;
        }

        var rows = item switch
        {
            Movie => await TitleRowsAsync(item, "movie", languages, ct).ConfigureAwait(false),
            Series => await TitleRowsAsync(item, "tv", languages, ct).ConfigureAwait(false),
            BoxSet => await TitleRowsAsync(item, "collection", languages, ct).ConfigureAwait(false),
            Season season => await SeasonRowsAsync(season, languages, ct).ConfigureAwait(false),
            _ => [],
        };
        await _index.SaveAsync(rows, ct).ConfigureAwait(false);
        await _images.FetchAsync(item, languages, ct).ConfigureAwait(false); // posters, logos and thumbs in those languages (never throws)
        return rows.Count;
    }

    /// <summary>Whether TMDB's name for an untranslated episode is a placeholder ("Episode 3", "Épisode 3").</summary>
    /// <param name="name">The name.</param>
    /// <returns>True for a placeholder.</returns>
    public static bool IsPlaceholderEpisodeName(string? name) => name is null || PlaceholderEpisode().IsMatch(name);

    [GeneratedRegex(@"^\s*(episode|épisode|episodio|episódio|folge|aflevering|odcinek|jakso|avsnitt|afsnit|epizod|серия|第)\s*\d+\s*(話|集)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderEpisode();

    private static int? TmdbId(BaseItem? item)
        => item is not null && item.TryGetProviderId(MetadataProvider.Tmdb, out var id) && int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private async Task<List<ItemTranslation>> TitleRowsAsync(BaseItem item, string kind, IReadOnlyList<string> languages, CancellationToken ct)
    {
        if (TmdbId(item) is not { } tmdbId)
        {
            return [];
        }

        var translations = await _tmdb.GetTranslationsAsync(kind, tmdbId, ct).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var country = item.GetPreferredMetadataCountryCode();
        return languages.Select(language =>
        {
            var tag = LanguageTags.PickVariant(language, translations.Select(t => t.Tag), country);
            var t = tag is null ? null : translations.First(x => LanguageTags.Normalize(x.Tag) == tag);
            return Row(item.Id, language, tag, t?.Title, t?.Overview, t?.Tagline, now);
        }).ToList();
    }

    private async Task<List<ItemTranslation>> SeasonRowsAsync(Season season, IReadOnlyList<string> languages, CancellationToken ct)
    {
        var series = season.Series;
        if (TmdbId(series) is not { } seriesId || season.IndexNumber is not { } number)
        {
            return [];
        }

        var episodes = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            AncestorIds = [series.Id],
            ParentIndexNumber = number,
            Recursive = true,
        }).OfType<Episode>().Where(e => e.IndexNumber is not null).ToList();

        var rows = new List<ItemTranslation>();
        var now = DateTime.UtcNow;
        foreach (var language in languages)
        {
            var text = await _tmdb.GetSeasonAsync(seriesId, number, language, ct).ConfigureAwait(false);
            rows.Add(Row(season.Id, language, text is null ? null : language, text?.Name, text?.Overview, null, now));
            foreach (var episode in episodes)
            {
                var e = text?.Episodes.FirstOrDefault(x => x.Number == episode.IndexNumber);
                var name = IsPlaceholderEpisodeName(e?.Name) ? null : e!.Name;
                var hasText = name is not null || e?.Overview is not null;
                rows.Add(Row(episode.Id, language, hasText ? language : null, name, e?.Overview, null, now));
            }
        }

        return rows;
    }

    private ItemTranslation Row(Guid itemId, string language, string? variant, string? name, string? overview, string? tagline, DateTime now) => new()
    {
        ItemId = itemId,
        Language = language,
        Variant = variant,
        Name = name,
        Overview = overview,
        Tagline = tagline,
        SortName = SortNames.Create(name, language, _config.Configuration),
        CleanName = SortNames.Clean(name),
        FetchedAt = now,
    };
}
