#pragma warning disable RS0030 // Guid equality reads best in assertions on ids
using System.Globalization;
using System.Net;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Data.Entities;
using Jellyboost.Languages;
using Jellyboost.Languages.Tmdb;
using Jellyboost.Prune;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>
/// Per-user languages, phase 2 ("Coverage"): search hints, genres, collections, generated season names, Prune notice titles
/// and the administrator's status. A French movie library (with a collection) and an English series, fetched by the nightly
/// task itself from the scripted TMDB.
/// </summary>
[Collection("Archive")]
public sealed class LanguagesCoverageTests : ArchiveTestBase, IClassFixture<LanguagesFactory>, IAsyncLifetime
{
    private static readonly SemaphoreSlim Setup = new(1, 1);
    private static World? _world;

    private readonly LanguagesFactory _lf;

    public LanguagesCoverageTests(LanguagesFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
        _lf = factory;
    }

    private UserLanguageStore Users => _f.Services.GetRequiredService<UserLanguageStore>();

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
    public void Registrations_AreTheLanguagesOnes()
    {
        Assert.IsType<TranslatedNames>(_f.Services.GetRequiredService<IUserItemNames>());
    }

    [Fact]
    public async Task SearchHints_NamesInTheReadersLanguage()
    {
        var w = _world!;
        await SetAsync(w, "en");

        // found by its English and its French title; the hint carries the English one
        Assert.Equal(["Frozen"], (await HintsAsync(w, "frozen", "Movie")).Select(h => h.Name));
        Assert.Equal(["Frozen"], (await HintsAsync(w, "reine", "Movie")).Select(h => h.Name));

        await SetAsync(w, "fr");
        var episode = Assert.Single(await HintsAsync(w, "debut", "Episode"));
        Assert.Equal("Le Début", episode.Name);
        Assert.Equal("Le Spectacle", episode.Series);

        await SetAsync(w, null);
        Assert.Equal(["La Reine des neiges"], (await HintsAsync(w, "reine", "Movie")).Select(h => h.Name));
    }

    [Fact]
    public async Task Genres_OnItemsAndOnTheirOwn()
    {
        var w = _world!;
        await SetAsync(w, "en");

        using (var movie = JsonDocument.Parse(await GetAsync(w.Client, $"Users/{w.UserId}/Items/{w.Frozen}?Fields=Genres")))
        {
            // "Nanar" is not TMDB's: it stays
            Assert.Equal(["Animation", "Family", "Nanar"], Strings(movie.RootElement.GetProperty("Genres")));
            var items = movie.RootElement.GetProperty("GenreItems").EnumerateArray().ToArray();
            Assert.Equal(["Animation", "Family", "Nanar"], items.Select(i => i.GetProperty("Name").GetString() ?? string.Empty));
            Assert.Equal(Library.GetGenre("Familial").Id, Guid.Parse(items[1].GetProperty("Id").GetString()!)); // the link still goes to the library genre
        }

        using (var genre = JsonDocument.Parse(await GetAsync(w.Client, $"Genres/Familial?userId={w.UserId}")))
        {
            Assert.Equal("Family", genre.RootElement.GetProperty("Name").GetString());
        }

        // the genre lists (/Genres) build their entries with GetItemByNameDto
        var user = _f.Services.GetRequiredService<IUserManager>().GetUserById(w.UserId);
        var byName = _f.Services.GetRequiredService<IDtoService>().GetItemByNameDto(Library.GetGenre("Familial"), new DtoOptions(true), null, user);
        Assert.Equal("Family", byName.Name);

        // a series takes TMDB's TV list
        await SetAsync(w, "fr");
        using var series = JsonDocument.Parse(await GetAsync(w.Client, $"Users/{w.UserId}/Items/{w.Series}?Fields=Genres"));
        Assert.Equal(["Drame", "Science-Fiction & Fantastique"], Strings(series.RootElement.GetProperty("Genres")));
    }

    [Fact]
    public async Task Collection_FetchedByTheTaskAndTranslated()
    {
        var w = _world!;
        Assert.Equal("Frozen Collection", _f.Services.GetRequiredService<TranslationIndex>().Get("en", w.BoxSet)?.Name);

        await SetAsync(w, "en");
        using var dto = JsonDocument.Parse(await GetAsync(w.Client, $"Users/{w.UserId}/Items/{w.BoxSet}?Fields=Overview"));
        Assert.Equal("Frozen Collection", dto.RootElement.GetProperty("Name").GetString());
        Assert.Equal("The Frozen films.", dto.RootElement.GetProperty("Overview").GetString());
    }

    [Fact]
    public async Task SeasonNames_RebuiltWhenTmdbHasNone()
    {
        var w = _world!;
        await SetAsync(w, "fr");

        using (var seasons = JsonDocument.Parse(await GetAsync(w.Client, $"Shows/{w.Series}/Seasons?userId={w.UserId}")))
        {
            Assert.Equal(["Saison 1"], seasons.RootElement.GetProperty("Items").EnumerateArray().Select(i => i.GetProperty("Name").GetString() ?? string.Empty));
        }

        using (var episodes = JsonDocument.Parse(await GetAsync(w.Client, $"Shows/{w.Series}/Episodes?userId={w.UserId}&seasonId={w.Season}")))
        {
            Assert.All(episodes.RootElement.GetProperty("Items").EnumerateArray(), e => Assert.Equal("Saison 1", e.GetProperty("SeasonName").GetString()));
        }

        await SetAsync(w, "de");
        using var german = JsonDocument.Parse(await GetAsync(w.Client, $"Users/{w.UserId}/Items/{w.Season}"));
        Assert.Equal("Staffel 1", german.RootElement.GetProperty("Name").GetString());
    }

    [Fact]
    public async Task PruneNotices_TitlesInTheReadersLanguage()
    {
        var w = _world!;
        var store = _f.Services.GetRequiredService<PruneNoticeStore>();
        var now = DateTime.UtcNow;
        PruneNotice movie = new() { Id = Guid.NewGuid(), Kind = "movie", ItemId = w.Frozen, Title = "La Reine des neiges", Bytes = 1, AnnouncedAt = now, PruneAt = now.AddDays(7) };
        PruneNotice season = new() { Id = Guid.NewGuid(), Kind = "season", ItemId = w.Season, SeriesId = w.Series, Title = "The Show S01", Bytes = 1, AnnouncedAt = now, PruneAt = now.AddDays(7) };
        await store.AddAsync([movie, season], CancellationToken.None);
        try
        {
            await SetAsync(w, "en");
            var titles = await NoticeTitlesAsync(w);
            Assert.Equal("Frozen", titles[movie.Id]);
            Assert.Equal("The Show S01", titles[season.Id]); // English is the series' own language

            await SetAsync(w, "fr");
            titles = await NoticeTitlesAsync(w);
            Assert.Equal("La Reine des neiges", titles[movie.Id]);
            Assert.Equal("Le Spectacle S01", titles[season.Id]);

            // the stored titles stay as announced
            Assert.Equal("La Reine des neiges", (await store.GetAsync(movie.Id, CancellationToken.None))!.Title);
            Assert.Equal("The Show S01", (await store.GetAsync(season.Id, CancellationToken.None))!.Title);
        }
        finally
        {
            foreach (var id in new[] { movie.Id, season.Id })
            {
                await store.UpdateAsync(id, n => n.State = PruneNotice.CancelledBySystem, CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task Status_PerLanguageAndUnderstood()
    {
        var w = _world!;
        await Users.SetAsync(w.UserId, "en", ["fr", "de", "en"], CancellationToken.None);
        using (var doc = JsonDocument.Parse(await GetAsync(w.Client, "Jellyboost/Languages/Status")))
        {
            var root = doc.RootElement;
            Assert.Equal(["fr", "en"], Strings(root.GetProperty("HouseholdLanguages")));
            var en = Assert.Single(root.GetProperty("Languages").EnumerateArray());
            Assert.Equal("en", en.GetProperty("Language").GetString());
            Assert.Equal(1, en.GetProperty("Users").GetInt32());
            Assert.Equal([w.UserName], Strings(en.GetProperty("UserNames")));
            Assert.True(en.GetProperty("TranslatedItems").GetInt32() >= 3); // two movies and the collection
            Assert.Equal(0, en.GetProperty("MissingItems").GetInt32()); // the series is English: nothing to fetch
            Assert.NotEqual(JsonValueKind.Null, en.GetProperty("GenresFetchedAt").ValueKind);

            var other = Assert.Single(root.GetProperty("OtherUnderstoodLanguages").EnumerateArray());
            Assert.Equal("de", other.GetProperty("Language").GetString());
            Assert.Equal([w.UserName], Strings(other.GetProperty("UserNames")));
        }

        // nobody fetched German yet: two movies, the collection, the series and its season
        await Users.SetAsync(w.UserId, "de", [], CancellationToken.None);
        using (var doc = JsonDocument.Parse(await GetAsync(w.Client, "Jellyboost/Languages/Status")))
        {
            var de = Assert.Single(doc.RootElement.GetProperty("Languages").EnumerateArray());
            Assert.Equal(5, de.GetProperty("MissingItems").GetInt32());
            Assert.Equal(0, de.GetProperty("TranslatedItems").GetInt32());
            Assert.Empty(doc.RootElement.GetProperty("OtherUnderstoodLanguages").EnumerateArray());
        }
    }

    [Fact]
    public async Task Fetch_QueuesTheTask()
    {
        var w = _world!;
        using var res = await w.Client.PostAsync("Jellyboost/Languages/Fetch", null);
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
    }

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray();

    private async Task SetAsync(World w, string? language)
        => await Users.SetAsync(w.UserId, language, [], CancellationToken.None);

    private async Task<(string Name, string? Series)[]> HintsAsync(World w, string term, string type)
    {
        using var doc = JsonDocument.Parse(await GetAsync(w.Client, $"Search/Hints?userId={w.UserId}&searchTerm={Uri.EscapeDataString(term)}&includeItemTypes={type}"));
        return doc.RootElement.GetProperty("SearchHints").EnumerateArray()
            .Select(h => (h.GetProperty("Name").GetString() ?? string.Empty, h.TryGetProperty("Series", out var s) ? s.GetString() : null))
            .ToArray();
    }

    private async Task<Dictionary<Guid, string>> NoticeTitlesAsync(World w)
    {
        using var doc = JsonDocument.Parse(await GetAsync(w.Client, "Jellyboost/Prune/Notices"));
        return doc.RootElement.GetProperty("Notices").EnumerateArray()
            .ToDictionary(n => Guid.Parse(n.GetProperty("Id").GetString()!), n => n.GetProperty("Title").GetString() ?? string.Empty);
    }

    private async Task<World> BuildAsync()
    {
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var tmdb = _lf.Tmdb;

        // TMDB's genre lists, in the library languages and the readers' ones
        tmdb.Genres[("movie", "fr")] = [new TmdbGenre(16, "Animation"), new TmdbGenre(10751, "Familial"), new TmdbGenre(18, "Drame")];
        tmdb.Genres[("movie", "en")] = [new TmdbGenre(16, "Animation"), new TmdbGenre(10751, "Family"), new TmdbGenre(18, "Drama")];
        tmdb.Genres[("tv", "fr")] = [new TmdbGenre(18, "Drame"), new TmdbGenre(10765, "Science-Fiction & Fantastique")];
        tmdb.Genres[("tv", "en")] = [new TmdbGenre(18, "Drama"), new TmdbGenre(10765, "Sci-Fi & Fantasy")];

        // a French movie library
        var films = await AddLibraryAsync("Films FR", CollectionTypeOptions.movies, o => o.PreferredMetadataLanguage = "fr", "Movie");
        (string Folder, int Tmdb, string En, string[] Genres)[] movies =
        [
            ("La Reine des neiges (2013)", 109445, "Frozen", ["Animation", "Familial", "Nanar"]),
            ("Le Roi Lion (1994)", 8587, "The Lion King", ["Animation"]),
        ];
        foreach (var m in movies)
        {
            Fake(Path.Combine(films, m.Folder, m.Folder + ".mkv"), 4096);
            tmdb.Titles[("movie", m.Tmdb)] = [new TmdbTranslation("en-US", m.En, null, null)];
        }

        // an English series whose season has no name on TMDB
        var shows = await AddLibraryAsync("Shows EN", CollectionTypeOptions.tvshows, o => o.PreferredMetadataLanguage = "en", "Series", "Season", "Episode");
        Fake(Path.Combine(shows, "The Show", "Season 01", "The Show S01E01.mkv"), 1024);
        tmdb.Titles[("tv", 1399)] = [new TmdbTranslation("fr-FR", "Le Spectacle", null, null)];
        tmdb.Seasons[(1399, 1, "fr")] = new TmdbSeasonText(null, null, [new TmdbEpisodeText(1, "Le Début", null)]);

        await ScanAsync();

        var movieItems = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie], Recursive = true }).OfType<Movie>().ToList();
        foreach (var m in movies)
        {
            var item = movieItems.Single(i => i.Path.Contains(m.Folder, StringComparison.Ordinal));
            item.Name = m.Folder[..m.Folder.LastIndexOf(" (", StringComparison.Ordinal)];
            item.Genres = m.Genres;
            item.SetProviderId(MetadataProvider.Tmdb, m.Tmdb.ToString(CultureInfo.InvariantCulture));
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        }

        foreach (var genre in movies.SelectMany(m => m.Genres).Concat(["Drama", "Sci-Fi & Fantasy"]).Distinct())
        {
            Library.GetGenre(genre); // what the genre validator of a scan does
        }

        var series = Assert.IsType<Series>(Library.FindByPath(Path.Combine(shows, "The Show"), true));
        series.SetProviderId(MetadataProvider.Tmdb, "1399");
        series.Genres = ["Drama", "Sci-Fi & Fantasy"];
        await series.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        var season = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Season], ParentId = series.Id }).OfType<Season>().Single();
        Assert.Equal("Season 1", season.Name); // what Jellyfin made up, in the server's language

        // a collection of the French library, known to TMDB
        var frozen = movieItems.Single(i => i.Path.Contains("Reine", StringComparison.Ordinal));
        var boxSet = await _f.Services.GetRequiredService<ICollectionManager>().CreateCollectionAsync(new CollectionCreationOptions
        {
            Name = "La Reine des neiges - Saga",
            ItemIdList = [frozen.Id.ToString("N", CultureInfo.InvariantCulture)],
            ProviderIds = new Dictionary<string, string> { [MetadataProvider.Tmdb.ToString()] = "386382" },
        });
        boxSet.PreferredMetadataLanguage = "fr";
        await boxSet.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        tmdb.Titles[("collection", 386382)] = [new TmdbTranslation("en-US", "Frozen Collection", "The Frozen films.", null)];

        // the nightly task, once per language the tests read
        var task = ActivatorUtilities.CreateInstance<FetchTranslationsTask>(_f.Services);
        foreach (var language in new[] { "en", "fr" })
        {
            await Users.SetAsync(userId, language, [], CancellationToken.None);
            await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        }

        await Users.SetAsync(userId, null, [], CancellationToken.None);
        var userName = _f.Services.GetRequiredService<IUserManager>().GetUserById(userId)!.Username;
        var moviesRoot = Library.GetUserRootFolder().Children.Single(c => c.Name == "Films FR");
        return new World(client, userId, userName, moviesRoot.Id, frozen.Id, series.Id, season.Id, boxSet.Id);
    }

    private sealed record World(HttpClient Client, Guid UserId, string UserName, Guid Movies, Guid Frozen, Guid Series, Guid Season, Guid BoxSet);
}
