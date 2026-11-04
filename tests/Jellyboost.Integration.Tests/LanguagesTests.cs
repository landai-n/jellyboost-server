#pragma warning disable RS0030 // Guid equality reads best in assertions on ids
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jellyboost.Languages;
using Jellyboost.Languages.Tmdb;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>TMDB as the tests script it: translations per movie, series and collection, seasons and genre lists per language. Counts the calls.</summary>
public sealed class FakeTmdb : ITmdbTranslationSource
{
    private int _calls;

    public ConcurrentDictionary<(string Kind, int Id), TmdbTranslation[]> Titles { get; } = new();

    public ConcurrentDictionary<(int Series, int Season, string Language), TmdbSeasonText> Seasons { get; } = new();

    public ConcurrentDictionary<(string Kind, string Language), TmdbGenre[]> Genres { get; } = new();

    public int Calls => Volatile.Read(ref _calls);

    public Task<IReadOnlyList<TmdbTranslation>> GetTranslationsAsync(string kind, int tmdbId, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult<IReadOnlyList<TmdbTranslation>>(Titles.TryGetValue((kind, tmdbId), out var t) ? t : []);
    }

    public Task<TmdbSeasonText?> GetSeasonAsync(int seriesTmdbId, int seasonNumber, string language, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(Seasons.TryGetValue((seriesTmdbId, seasonNumber, language), out var s) ? s : null);
    }

    public Task<IReadOnlyList<TmdbGenre>> GetGenresAsync(string kind, string language, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult<IReadOnlyList<TmdbGenre>>(Genres.TryGetValue((kind, language), out var g) ? g : []);
    }
}

/// <summary>The archive server with the scripted TMDB.</summary>
public sealed class LanguagesFactory : ArchiveFactory
{
    public FakeTmdb Tmdb { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => services.AddSingleton<ITmdbTranslationSource>(Tmdb));
    }
}

/// <summary>
/// Per-user languages: a French movie library read in English (titles, overviews, sorting, the A–Z bar, paging, search), a
/// series read in French (season and episode names, the series name on episodes), and the languages API. Each test sets the
/// languages it needs and puts them back.
/// </summary>
[Collection("Archive")]
public sealed class LanguagesTests : ArchiveTestBase, IClassFixture<LanguagesFactory>, IAsyncLifetime
{
    private static readonly SemaphoreSlim Setup = new(1, 1);
    private static World? _world;

    private readonly LanguagesFactory _lf;

    public LanguagesTests(LanguagesFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
        _lf = factory;
    }

    private UserLanguageStore Users => _f.Services.GetRequiredService<UserLanguageStore>();

    private TranslationIndex Index => _f.Services.GetRequiredService<TranslationIndex>();

    public async Task InitializeAsync()
    {
        await Setup.WaitAsync();
        try
        {
            _world ??= await BuildAsync();
        }
        finally
        {
            Setup.Release();
        }
    }

    public async Task DisposeAsync()
    {
        var client = await ClientAsync();
        await Users.SetAsync(await UserIdAsync(client), null, [], CancellationToken.None);
    }

    [Fact]
    public void Decorators_AreTheServicesTheServerUses()
    {
        Assert.IsType<TranslatingDtoService>(_f.Services.GetRequiredService<IDtoService>());
        Assert.IsType<TranslatingItemRepository>(_f.Services.GetRequiredService<IItemRepository>());
    }

    [Fact]
    public async Task LibraryLanguage_Unchanged()
    {
        var w = _world!;
        var (names, total) = await MoviesAsync(w, "SortBy=SortName");
        // the server removes English articles only, as upstream does: "La", "Le", "Les" still count in the French library
        Assert.Equal(["La Reine des neiges", "Le Roi Lion", "Les Aventuriers de l'arche perdue"], names);
        Assert.Equal(3, total);
    }

    [Fact]
    public async Task English_TitlesOverviewsAndOrder()
    {
        var w = _world!;
        await SetAsync(w, "en");

        var (names, total) = await MoviesAsync(w, "SortBy=SortName&Fields=Overview");
        Assert.Equal(["Frozen", "The Lion King", "Raiders of the Lost Ark"], names);
        Assert.Equal(3, total);

        using var dto = JsonDocument.Parse(await GetAsync(w.Client, $"Users/{w.UserId}/Items/{w.Frozen}"));
        Assert.Equal("Frozen", dto.RootElement.GetProperty("Name").GetString());
        Assert.Equal("Anna sets out to find her sister.", dto.RootElement.GetProperty("Overview").GetString());

        var (descending, _) = await MoviesAsync(w, "SortBy=SortName&SortOrder=Descending");
        Assert.Equal(["Raiders of the Lost Ark", "The Lion King", "Frozen"], descending);
    }

    [Fact]
    public async Task English_PagingAndAtoZ()
    {
        var w = _world!;
        await SetAsync(w, "en");

        var (page, total) = await MoviesAsync(w, "SortBy=SortName&StartIndex=1&Limit=1");
        Assert.Equal(["The Lion King"], page);
        Assert.Equal(3, total);

        var (startsWithL, lTotal) = await MoviesAsync(w, "SortBy=SortName&NameStartsWith=l");
        Assert.Equal(["The Lion King"], startsWithL);
        Assert.Equal(1, lTotal);

        var (lessThanM, _) = await MoviesAsync(w, "SortBy=SortName&NameLessThan=m");
        Assert.Equal(["Frozen", "The Lion King"], lessThanM);
    }

    [Fact]
    public async Task English_SearchInTheLibraryAndTheUsersLanguage()
    {
        var w = _world!;
        await SetAsync(w, "en");

        Assert.Equal(["Frozen"], (await MoviesAsync(w, "SearchTerm=frozen")).Names);
        Assert.Equal(["Frozen"], (await MoviesAsync(w, "SearchTerm=reine")).Names);
        Assert.Equal(["Raiders of the Lost Ark"], (await MoviesAsync(w, "SearchTerm=raiders")).Names);

        // German is nobody's language here: its titles are not searched
        Assert.Empty((await MoviesAsync(w, "SearchTerm=eiskonigin")).Names);
    }

    [Fact]
    public async Task French_SeasonEpisodeAndSeriesNames()
    {
        var w = _world!;
        await SetAsync(w, "fr");

        using var episodes = JsonDocument.Parse(await GetAsync(w.Client, $"Shows/{w.Series}/Episodes?userId={w.UserId}&seasonId={w.Season1}&Fields=Overview"));
        var items = episodes.RootElement.GetProperty("Items").EnumerateArray().ToArray();
        // "Épisode 2" is TMDB's placeholder: the library name stays
        Assert.Equal(["Le Début", "Ep 2 library name"], items.Select(i => i.GetProperty("Name").GetString() ?? string.Empty));
        Assert.All(items, i => Assert.Equal("Le Spectacle", i.GetProperty("SeriesName").GetString()));
        Assert.All(items, i => Assert.Equal("Saison des débuts", i.GetProperty("SeasonName").GetString()));

        // the library has no overview: TMDB's fills in
        Assert.Equal("La première fois.", items[0].GetProperty("Overview").GetString());
    }

    [Fact]
    public async Task Api_ReadsAndWritesTheLanguages()
    {
        var w = _world!;
        using (var res = await w.Client.PostAsJsonAsync($"Jellyboost/Languages/Users/{w.UserId}", new { metadataLanguage = "EN", understoodLanguages = new[] { "fr", "en", "fr" } }))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        using var doc = JsonDocument.Parse(await GetAsync(w.Client, $"Jellyboost/Languages/Users/{w.UserId}"));
        Assert.Equal("en", doc.RootElement.GetProperty("MetadataLanguage").GetString());
        Assert.Equal(["fr", "en"], doc.RootElement.GetProperty("UnderstoodLanguages").EnumerateArray().Select(e => e.GetString() ?? string.Empty));
        Assert.Contains("fr", doc.RootElement.GetProperty("LibraryLanguages").EnumerateArray().Select(e => e.GetString() ?? string.Empty));

        using var bad = await w.Client.PostAsJsonAsync($"Jellyboost/Languages/Users/{w.UserId}", new { metadataLanguage = "xx", understoodLanguages = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        using var other = await w.Client.GetAsync($"Jellyboost/Languages/Users/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [Fact]
    public void Fetch_SkipsTheLibraryLanguageAndFreshRows()
    {
        var w = _world!;
        var fetcher = _f.Services.GetRequiredService<TranslationFetcher>();
        var movie = Library.GetItemById(w.Frozen)!;
        Assert.Empty(fetcher.Missing(movie, ["fr"], TranslationFetcher.MaxAge)); // the library already is French
        Assert.Empty(fetcher.Missing(movie, ["en"], TranslationFetcher.MaxAge)); // fetched in the setup
        Assert.Equal(["en"], fetcher.Missing(movie, ["en"], TimeSpan.Zero));
    }

    private async Task SetAsync(World w, string language)
        => await Users.SetAsync(w.UserId, language, [], CancellationToken.None);

    private async Task<(string[] Names, int Total)> MoviesAsync(World w, string query)
    {
        using var doc = JsonDocument.Parse(await GetAsync(w.Client, $"Users/{w.UserId}/Items?ParentId={w.Movies}&IncludeItemTypes=Movie&Recursive=true&EnableTotalRecordCount=true&{query}"));
        return (
            doc.RootElement.GetProperty("Items").EnumerateArray().Select(i => i.GetProperty("Name").GetString() ?? string.Empty).ToArray(),
            doc.RootElement.GetProperty("TotalRecordCount").GetInt32());
    }

    private async Task<World> BuildAsync()
    {
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);

        // a French movie library
        var films = await AddLibraryAsync("Films FR", CollectionTypeOptions.movies, o => o.PreferredMetadataLanguage = "fr", "Movie");
        (string Folder, int Tmdb, string En, string Overview)[] movies =
        [
            ("Le Roi Lion (1994)", 8587, "The Lion King", "A lion cub becomes king."),
            ("La Reine des neiges (2013)", 109445, "Frozen", "Anna sets out to find her sister."),
            ("Les Aventuriers de l'arche perdue (1981)", 85, "Raiders of the Lost Ark", "An archaeologist races the Nazis."),
        ];
        foreach (var m in movies)
        {
            Fake(Path.Combine(films, m.Folder, m.Folder + ".mkv"), 4096);
            _lf.Tmdb.Titles[("movie", m.Tmdb)] =
            [
                new TmdbTranslation("en-US", m.En, m.Overview, null),
                new TmdbTranslation("de-DE", m.En == "Frozen" ? "Die Eiskönigin" : null, null, null),
            ];
        }

        // an English series
        var shows = await AddLibraryAsync("Shows EN", CollectionTypeOptions.tvshows, o => o.PreferredMetadataLanguage = "en", "Series", "Season", "Episode");
        Fake(Path.Combine(shows, "The Show", "Season 01", "The Show S01E01.mkv"), 1024);
        Fake(Path.Combine(shows, "The Show", "Season 01", "The Show S01E02.mkv"), 1025);
        _lf.Tmdb.Titles[("tv", 1399)] = [new TmdbTranslation("fr-FR", "Le Spectacle", "Une série.", null)];
        _lf.Tmdb.Seasons[(1399, 1, "fr")] = new TmdbSeasonText("Saison des débuts", null, [new TmdbEpisodeText(1, "Le Début", "La première fois."), new TmdbEpisodeText(2, "Épisode 2", null)]);

        await ScanAsync();

        var movieItems = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie], Recursive = true }).OfType<Movie>().ToList();
        foreach (var m in movies)
        {
            var item = movieItems.Single(i => i.Path.Contains(m.Folder, StringComparison.Ordinal));
            item.Name = m.Folder[..m.Folder.LastIndexOf(" (", StringComparison.Ordinal)];
            item.OriginalTitle = item.Name;
            item.SetProviderId(MetadataProvider.Tmdb, m.Tmdb.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        }

        var series = Assert.IsType<Series>(Library.FindByPath(Path.Combine(shows, "The Show"), true));
        series.SetProviderId(MetadataProvider.Tmdb, "1399");
        await series.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        var season = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Season], ParentId = series.Id }).OfType<Season>().Single();
        var episode2 = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode], AncestorIds = [series.Id], Recursive = true }).OfType<Episode>().Single(e => e.IndexNumber == 2);
        episode2.Name = "Ep 2 library name";
        await episode2.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);

        // what the nightly task does, for the two languages the tests read
        var fetcher = _f.Services.GetRequiredService<TranslationFetcher>();
        foreach (var item in movieItems.Cast<BaseItem>().Append(series).Append(season))
        {
            var fresh = Library.GetItemById(item.Id)!;
            await fetcher.FetchAsync(fresh, fetcher.Missing(fresh, ["en", "fr"], TranslationFetcher.MaxAge), CancellationToken.None);
        }

        var moviesRoot = Library.GetUserRootFolder().Children.Single(c => c.Name == "Films FR");
        return new World(client, userId, moviesRoot.Id, movieItems.Single(i => i.Path.Contains("Reine", StringComparison.Ordinal)).Id, series.Id, season.Id);
    }

    private sealed record World(HttpClient Client, Guid UserId, Guid Movies, Guid Frozen, Guid Series, Guid Season1);
}
