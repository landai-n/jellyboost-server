using System.Net;
using System.Web;
using Jellyboost.Abstractions;
using Jellyboost.Discover.Grab;
using Jellyboost.Grab;
using Jellyboost.Discover.Configuration;
using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Tmdb;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyboost.Discover.Tests;

/// <summary>Discover in each user's metadata language: which language, and no list shared between languages.</summary>
public sealed class LocaleTests : IDisposable
{
    private static readonly Guid French = Guid.NewGuid();
    private static readonly Guid German = Guid.NewGuid();
    private static readonly Guid NoLanguage = Guid.NewGuid();

    private readonly TestDatabase _db = new();
    private readonly FakeTmdb _tmdb = new();
    private readonly JellyboostDiscoverConfiguration _cfg = new() { Region = "FR" };
    private readonly FeedService _feeds;

    public LocaleTests()
    {
        var languages = new Mock<IUserMetadataLanguage>();
        languages.Setup(l => l.GetMetadataLanguage(French)).Returns("fr");
        languages.Setup(l => l.GetMetadataLanguage(German)).Returns("de");

        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(Array.Empty<BaseItem>());
        library.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>());
        var server = new Mock<IServerConfigurationManager>();
        server.Setup(s => s.Configuration).Returns(new ServerConfiguration { PreferredMetadataLanguage = "it" });
        var factory = new Factory(_tmdb);
        var grab = new GrabLibrary(new GrabClient(factory, new StaticGrabConnectionProvider(null), NullLogger<GrabClient>.Instance), NullLogger<GrabLibrary>.Instance);
        var tmdb = new TmdbClient(factory, () => new TmdbOptions { Url = "https://tmdb.test/3/", Token = "eyJhbGciOi.payload.sig" }, NullLogger<TmdbClient>.Instance);
        _feeds = new FeedService(
            tmdb,
            grab,
            _db.NewStore(),
            new LibraryIndex(library.Object),
            new PosterResolver(tmdb, library.Object, Mock.Of<IDtoService>(), Mock.Of<IUserManager>(), server.Object, languages.Object, NullLogger<PosterResolver>.Instance),
            new WatchHistory(library.Object, Mock.Of<IUserManager>(), Mock.Of<IUserDataManager>()),
            () => _cfg,
            server.Object,
            languages.Object,
            NullLogger<FeedService>.Instance);
    }

    public void Dispose()
    {
        _feeds.ClearCaches();
        _db.Dispose();
    }

    [Theory]
    [InlineData("fr", "de", "it", "fr")]
    [InlineData(null, "de", "it", "de")]
    [InlineData(" ", "", "it", "it")]
    [InlineData(null, null, " pt-BR ", "pt-BR")]
    [InlineData(null, null, null, "en")]
    public void TheUserLanguageComesFirstThenDiscoverThenTheServer(string? user, string? discover, string? server, string expected)
    {
        Assert.Equal(expected, FeedService.ResolveLocale(user, discover, server));
    }

    [Fact]
    public void EachUserGetsTheirOwnLanguage()
    {
        Assert.Equal("fr", _feeds.LocaleFor(French.ToString("N")));
        Assert.Equal("de", _feeds.LocaleFor(German.ToString())); // with or without dashes
        Assert.Equal("it", _feeds.LocaleFor(NoLanguage.ToString("N")));
        Assert.Equal("it", _feeds.LocaleFor(null));
        _cfg.MetadataLanguage = "es";
        Assert.Equal("es", _feeds.LocaleFor(NoLanguage.ToString("N")));
        Assert.Equal("fr", _feeds.LocaleFor(French.ToString("N")));
    }

    [Fact]
    public async Task DetailsAreCachedPerLanguage()
    {
        var fr = await _feeds.GetDetailsAsync("movie", 42, French.ToString("N"), CancellationToken.None);
        var de = await _feeds.GetDetailsAsync("movie", 42, German.ToString("N"), CancellationToken.None);
        var frAgain = await _feeds.GetDetailsAsync("movie", 42, French.ToString("N"), CancellationToken.None);
        var other = await _feeds.GetDetailsAsync("movie", 42, NoLanguage.ToString("N"), CancellationToken.None);

        Assert.Equal("Title 42 fr", fr!.Item.Title);
        Assert.Equal("Title 42 de", de!.Item.Title);
        Assert.Equal("Title 42 fr", frAgain!.Item.Title);
        Assert.Equal("Title 42 it", other!.Item.Title);
        // the second French look-up came from the cache
        Assert.Equal(new[] { "fr", "de", "it" }, _tmdb.Languages("/movie/42"));
    }

    [Fact]
    public async Task RowsAndCatalogPagesAreCachedPerLanguage()
    {
        var row = _cfg.EffectiveRows().First(r => r.Enabled && r.Kind != RowKinds.Top10 && r.Kind != RowKinds.Recent);
        var frRow = await _feeds.GetRowPageAsync(row.Id, 1, "movie", French.ToString("N"), CancellationToken.None);
        var deRow = await _feeds.GetRowPageAsync(row.Id, 1, "movie", German.ToString("N"), CancellationToken.None);
        await _feeds.GetRowPageAsync(row.Id, 1, "movie", German.ToString("N"), CancellationToken.None);
        Assert.Equal("Discover fr", frRow!.Items.Single().Title);
        Assert.Equal("Discover de", deRow!.Items.Single().Title);
        Assert.Equal(new[] { "fr", "de" }, _tmdb.Languages("/discover/movie"));

        var frCatalog = await _feeds.GetCatalogPageAsync(8, "movie", "popular", null, 1, French.ToString("N"), CancellationToken.None);
        var deCatalog = await _feeds.GetCatalogPageAsync(8, "movie", "popular", null, 1, German.ToString("N"), CancellationToken.None);
        Assert.Equal("Discover fr", frCatalog!.Items.Single().Title);
        Assert.Equal("Discover de", deCatalog!.Items.Single().Title);
    }

    [Fact]
    public async Task SearchFindsTitlesOfOneTypeInTheUserLanguage()
    {
        var page = await _feeds.SearchAsync(" derry ", "tv", 2, French.ToString("N"), CancellationToken.None);
        var found = Assert.Single(page!.Items);
        Assert.Equal(("Found fr", "tv", 9, 2021), (found.Title, found.MediaType, found.TmdbId, found.Year));
        Assert.Equal(ItemStatus.Missing, found.Status);
        Assert.Equal((2, 3), (page.Page, page.TotalPages));
        Assert.Equal(new[] { "fr" }, _tmdb.Languages("/search/tv"));

        // nothing typed: nothing asked; a media type that does not exist: refused
        Assert.Empty((await _feeds.SearchAsync("  ", "movie", 1, French.ToString("N"), CancellationToken.None))!.Items);
        Assert.Empty(_tmdb.Languages("/search/movie"));
        Assert.Null(await _feeds.SearchAsync("derry", "person", 1, French.ToString("N"), CancellationToken.None));
    }

    [Fact]
    public async Task GenresAreInTheUserLanguage()
    {
        var fr = await _feeds.GetGenresAsync("movie", French.ToString("N"), CancellationToken.None);
        var de = await _feeds.GetGenresAsync("movie", German.ToString("N"), CancellationToken.None);
        Assert.Equal("Genre fr", fr.Single().Name);
        Assert.Equal("Genre de", de.Single().Name);
    }

    [Fact]
    public async Task RecommendationListsAreKeptPerLanguage()
    {
        // nothing watched: empty lists, but each user's list is stored under its own language
        await _feeds.GetRecommendationsAsync(French.ToString("N"), "all", false, CancellationToken.None);
        await _feeds.GetRecommendationsAsync(German.ToString("N"), "all", false, CancellationToken.None);
        var keys = _db.NewStore().LoadForYou().Keys.ToList();
        Assert.Contains(keys, k => k.StartsWith(French.ToString("N"), StringComparison.Ordinal) && k.EndsWith(":fr", StringComparison.Ordinal));
        Assert.Contains(keys, k => k.StartsWith(German.ToString("N"), StringComparison.Ordinal) && k.EndsWith(":de", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EachUserSeesThePosterTheLibraryWillShowThem()
    {
        // the library is in Italian (the server's language): Italian poster, whatever TMDB's default; a French reader gets the
        // French one (Jellyboost.Languages), a German reader the library's, since TMDB has no German poster
        var row = _cfg.EffectiveRows().First(r => r.Enabled && r.Kind != RowKinds.Top10 && r.Kind != RowKinds.Recent);
        var fr = await _feeds.GetRowPageAsync(row.Id, 1, "movie", French.ToString("N"), CancellationToken.None);
        var de = await _feeds.GetRowPageAsync(row.Id, 1, "movie", German.ToString("N"), CancellationToken.None);
        var none = await _feeds.GetRowPageAsync(row.Id, 1, "movie", NoLanguage.ToString("N"), CancellationToken.None);
        Assert.Equal("/fr.jpg", fr!.Items.Single().PosterPath);
        Assert.Equal("/it.jpg", de!.Items.Single().PosterPath);
        Assert.Equal("/it.jpg", none!.Items.Single().PosterPath);
        Assert.Null(none.Items.Single().PosterImageTag);
        Assert.Single(_tmdb.Languages("/movie/7/images")); // asked once for everyone

        // no posters to be had: TMDB's default stays
        var details = await _feeds.GetDetailsAsync("movie", 42, French.ToString("N"), CancellationToken.None);
        Assert.Equal("/default.jpg", details!.Item.PosterPath);
    }

    /// <summary>TMDB answering in the language asked for; jellyboost-grab is not configured, so never called.</summary>
    private sealed class FakeTmdb : HttpMessageHandler
    {
        private readonly List<(string Path, string? Language)> _calls = new();

        public IEnumerable<string?> Languages(string pathSuffix)
        {
            lock (_calls)
            {
                return _calls.Where(c => c.Path.EndsWith(pathSuffix, StringComparison.Ordinal)).Select(c => c.Language).ToList();
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var language = HttpUtility.ParseQueryString(request.RequestUri.Query)["language"];
            lock (_calls)
            {
                _calls.Add((path, language));
            }

            var json = path switch
            {
                "/3/movie/7/images"
                    => """{"posters":[{"file_path":"/default.jpg","iso_639_1":"en","vote_average":9.9,"vote_count":50},{"file_path":"/fr.jpg","iso_639_1":"fr","vote_average":1,"vote_count":1},{"file_path":"/it.jpg","iso_639_1":"it","vote_average":2,"vote_count":1},{"file_path":"/none.jpg","iso_639_1":"xx","vote_average":8,"vote_count":9}]}""",
                _ when path.EndsWith("/images", StringComparison.Ordinal)
                    => "{}",
                _ when path.StartsWith("/3/discover/", StringComparison.Ordinal)
                    => $$"""{"page":1,"total_pages":1,"results":[{"id":7,"title":"Discover {{language}}","popularity":1,"poster_path":"/default.jpg"}]}""",
                _ when path.StartsWith("/3/search/", StringComparison.Ordinal)
                    => $$"""{"page":2,"total_pages":3,"results":[{"id":0,"title":"No id"},{"id":9,"name":"Found {{language}}","first_air_date":"2021-01-15"}]}""",
                _ when path.StartsWith("/3/genre/", StringComparison.Ordinal)
                    => $$"""{"genres":[{"id":1,"name":"Genre {{language}}"}]}""",
                _ when path.StartsWith("/3/movie/", StringComparison.Ordinal)
                    => $$"""{"id":{{path.Split('/')[3]}},"title":"Title {{path.Split('/')[3]}} {{language}}","poster_path":"/default.jpg"}""",
                _ => "{}",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class Factory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _h;

        public Factory(HttpMessageHandler h) => _h = h;

        public HttpClient CreateClient(string name) => new(_h, disposeHandler: false);
    }
}
