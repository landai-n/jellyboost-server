using Jellyboost.Languages;
using Jellyboost.Services;
using Jellyboost.Services.Api;
using Jellyfin.Data.Enums;
using MediaBrowser.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyboost.Services.Tests;

public sealed class ServicesControllerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jb-svc-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ServiceRegistry _registry;
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<ILibraryMonitor> _monitor = new();
    private readonly Mock<IApplicationHost> _host = new();
    private readonly FakeLanguages _languages = new();

    public ServicesControllerTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "jellyboost-grab"));
        File.WriteAllText(Path.Combine(_dir, "jellyboost-grab", "service.json"), """{"name":"jellyboost-grab","url":"http://127.0.0.1:7980","token":"tok","version":"1.0.0"}""");
        _registry = new ServiceRegistry(new ServiceRegistryOptions { Directory = _dir }, NullLogger<ServiceRegistry>.Instance);
        _registry.Scan();
        _host.Setup(h => h.ApplicationVersionString).Returns("10.11.11-jb.4");
        _library.Setup(l => l.GetVirtualFolders()).Returns([new VirtualFolderInfo { Locations = ["/media/movies", "/media/series/"] }]);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class FakeLanguages : IUserLanguageList
    {
        public List<UserLanguages> Users { get; } = [new("fr", ["fr", "en"]), new(null, ["en"])];

        public IReadOnlyList<UserLanguages> All() => Users;
    }

    private ServicesController Controller(string? service = "jellyboost-grab", string? token = "tok")
    {
        var http = new DefaultHttpContext();
        if (service is not null)
        {
            http.Request.Headers[ServicesController.ServiceHeader] = service;
        }

        if (token is not null)
        {
            http.Request.Headers[ServicesController.TokenHeader] = token;
        }

        return new ServicesController(_registry, Mock.Of<IHttpClientFactory>(), _library.Object, _monitor.Object, _host.Object, _languages)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private static int? Status(IActionResult? r) => (r as ObjectResult)?.StatusCode ?? (r as StatusCodeResult)?.StatusCode;

    private static int? Status<T>(ActionResult<T> r) => Status(r.Result);

    [Fact]
    public void EveryEndpoint_Needs_TheServiceAndItsCurrentToken()
    {
        Assert.Equal(401, Status(Controller(token: null).Languages()));
        Assert.Equal(401, Status(Controller(token: "wrong").Tmdb()));
        Assert.Equal(401, Status(Controller(token: "wrong").Ping()));
        Assert.Equal(401, Status(Controller(token: "wrong").Library("movie", null)));
        Assert.Equal(401, Status(Controller(token: "wrong").Scan(new JellyboostScanRequest { Paths = ["/media/movies/A"] })));
        Assert.Equal(404, Status(Controller(service: "other").Ping()));
        Assert.Equal(404, Status(Controller(service: null).Ping()));
        _monitor.Verify(m => m.ReportFileSystemChanged(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void ARotatedToken_ClosesTheDoorOnTheOldOne()
    {
        Assert.Equal(200, Status(Controller().Ping()) ?? 200);
        File.WriteAllText(Path.Combine(_dir, "jellyboost-grab", "service.json"), """{"name":"jellyboost-grab","url":"http://127.0.0.1:7980","token":"new","version":"1.0.1"}""");
        _registry.Scan();

        Assert.Equal(401, Status(Controller(token: "tok").Ping()));
        Assert.Null(Status(Controller(token: "new").Ping()));
    }

    [Fact]
    public void Ping_NamesTheServiceAndTheJellyboostVersion()
    {
        var ok = Controller().Ping();

        Assert.Equal("""{ name = jellyboost-grab, jellyboostVersion = 10.11.11-jb.4 }""", ok.Value!.ToString());
    }

    [Fact]
    public void Languages_AreTheHouseholdAndEachUser_WithoutNamesOrIds()
    {
        var l = Controller().Languages().Value!;

        Assert.Equal(["fr", "en"], l.Household);
        Assert.Equal(2, l.Users.Count);
        Assert.Equal("fr", l.Users[0].MetadataLanguage);
        Assert.Equal(["fr", "en"], l.Users[0].Understood);
        Assert.DoesNotContain(typeof(JellyboostServiceUserLanguages).GetProperties(), p => p.Name is "Id" or "Name" or "UserId" or "UserName");
    }

    [Fact]
    public void Tmdb_GivesAKey()
    {
        var key = Controller().Tmdb().Value!.ToString()!;

        Assert.StartsWith("{ apiKey = ", key, StringComparison.Ordinal);
        Assert.True(key.Length > "{ apiKey =  }".Length);
    }

    private void Items(params BaseItem[] items)
        => _library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery q) => new QueryResult<BaseItem>(q.StartIndex ?? 0, items.Length, items.Skip(q.StartIndex ?? 0).Take(q.Limit ?? 1000).ToList()));

    [Fact]
    public void Library_ShapesAMovieASeriesAndAnEpisode_AndPages()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Heat", OriginalTitle = "Heat", ProductionYear = 1995, Path = "/media/movies/Heat (1995)/Heat.mkv" };
        movie.SetProviderId(MetadataProvider.Tmdb, "949");
        movie.SetProviderId(MetadataProvider.Imdb, "tt0113277");
        var seriesId = Guid.NewGuid();
        var episode = new Episode { Id = Guid.NewGuid(), Name = "Pilot", SeriesId = seriesId, ParentIndexNumber = 1, IndexNumber = 2, Path = "/media/series/Show/Season 1/S01E02.mkv" };
        episode.SetProviderId(MetadataProvider.Tvdb, "77");
        var bare = new Movie { Id = Guid.NewGuid(), Name = "Bare" };
        Items(movie, episode, bare);

        var all = Controller().Library("movie", null).Value!;
        var page = Controller().Library("movie", null, startIndex: 1, limit: 1).Value!;

        Assert.Equal(3, all.Total);
        var m = all.Items[0];
        Assert.Equal((movie.Id.ToString("N"), "movie", "Heat", 1995, 949, "tt0113277", null), (m.Id, m.Kind, m.Name, m.Year, m.TmdbId, m.ImdbId, m.SeriesId));
        Assert.Equal("/media/movies/Heat (1995)/Heat.mkv", m.Path);
        var e = all.Items[1];
        Assert.Equal(("episode", seriesId.ToString("N"), 1, 2, 77, null), (e.Kind, e.SeriesId, e.Season, e.Episode, e.TvdbId, e.TmdbId));
        Assert.Equal(("movie", null, null, null), (all.Items[2].Kind, all.Items[2].Path, all.Items[2].TmdbId, all.Items[2].Year));
        Assert.Equal(3, page.Total);
        Assert.Equal("episode", Assert.Single(page.Items).Kind);
    }

    [Theory]
    [InlineData("tv", 0, 10)]
    [InlineData(null, 0, 10)]
    [InlineData("movie", -1, 10)]
    [InlineData("movie", 0, 0)]
    [InlineData("movie", 0, 5000)]
    public void Library_RefusesBadParameters(string? kind, int start, int limit)
        => Assert.Equal(400, Status(Controller().Library(kind, null, start, limit)));

    [Fact]
    public void Library_OfASeriesAsksForItsEpisodes()
    {
        Items();
        InternalItemsQuery? asked = null;
        _library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>())).Callback((InternalItemsQuery q) => asked = q).Returns(new QueryResult<BaseItem>());
        var id = Guid.NewGuid();

        Controller().Library("episode", id.ToString("N"));

        Assert.Equal([id], asked!.AncestorIds);
        Assert.Equal([BaseItemKind.Episode], asked.IncludeItemTypes);
        Assert.Equal(400, Status(Controller().Library("episode", "not-an-id")));
    }

    [Fact]
    public void Scan_ReportsFoldersInsideTheLibrary_ToTheMonitor()
    {
        var r = Controller().Scan(new JellyboostScanRequest { Paths = ["/media/series/X/Season 1", "/media/movies"] });

        Assert.IsType<NoContentResult>(r);
        _monitor.Verify(m => m.ReportFileSystemChanged("/media/series/X/Season 1"), Times.Once);
        _monitor.Verify(m => m.ReportFileSystemChanged("/media/movies"), Times.Once);
    }

    [Theory]
    [InlineData("/media/music/A")]
    [InlineData("/media/moviesX/A")]
    [InlineData("/media/movies/../music")]
    [InlineData("/lts/movies/A")]
    [InlineData("")]
    public void Scan_RefusesAnythingOutsideTheLibrary_AndScansNothing(string path)
    {
        var r = Controller().Scan(new JellyboostScanRequest { Paths = ["/media/movies/A", path] });

        Assert.Equal(400, Status(r));
        _monitor.Verify(m => m.ReportFileSystemChanged(It.IsAny<string>()), Times.Never);
        Assert.Equal(400, Status(Controller().Scan(new JellyboostScanRequest())));
    }
}
