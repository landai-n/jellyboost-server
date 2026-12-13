using System.Collections.Concurrent;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Trailers;
using Jellyboost.Trailers.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyboost.Trailers.Tests;

public sealed class TrailerFixture : IDisposable
{
    public TrailerFixture()
    {
        Directory.CreateDirectory(Root);
        var config = new Mock<IConfigurationManager>();
        config.Setup(c => c.GetConfiguration(JellyboostTrailersConfiguration.Key)).Returns(() => Config);
        var paths = new Mock<IServerApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(Root);
        Store = new TrailerStore(config.Object, paths.Object);
    }

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "jbtrailers-" + Guid.NewGuid().ToString("N"));

    public JellyboostTrailersConfiguration Config { get; } = new();

    public TrailerStore Store { get; }

    public string Dir => Store.Settings.Directory;

    public void Dispose() => Directory.Delete(Root, true);
}

/// <summary>A household reading fixed languages.</summary>
public sealed class FixedLanguages : TrailerLanguages
{
    private readonly string[] _languages;

    public FixedLanguages(params string[] languages)
        : base(Mock.Of<IUserManager>(), NullUserMetadataLanguage.Instance)
    {
        _languages = languages;
    }

    public override IReadOnlyCollection<string> Household(BaseItem item) => _languages;
}

/// <summary>TMDB's videos of every title, or none known.</summary>
public sealed class FakeVideos : ITrailerVideoSource
{
    public List<TrailerVideo> Videos { get; } = new();

    public ConcurrentQueue<string> Asked { get; } = new();

    public bool Known { get; set; } = true;

    public Task<IReadOnlyList<TrailerVideo>?> GetAsync(string kind, int tmdbId, IReadOnlyCollection<string> languages, CancellationToken cancellationToken)
    {
        Asked.Enqueue($"{kind}/{tmdbId}?{string.Join(',', languages)}");
        return Task.FromResult<IReadOnlyList<TrailerVideo>?>(Known ? Videos.ToList() : null);
    }
}

/// <summary>Stores every video, except the blocked ones; can hold the first download until released.</summary>
public sealed class FakeFetcher : TrailerFetcher
{
    private readonly TrailerStore _store;

    public FakeFetcher(TrailerStore store, bool hold = false)
        : base(store, Mock.Of<IMediaEncoder>(), new ProcessRunner(), NullLogger<TrailerFetcher>.Instance)
    {
        _store = store;
        if (!hold)
        {
            Release.SetResult();
        }
    }

    public HashSet<string> Blocked { get; } = new();

    public ConcurrentQueue<string> Tried { get; } = new();

    public BlockingCollection<Guid> Stored { get; } = new();

    public TaskCompletionSource FirstStarted { get; } = new();

    public TaskCompletionSource Release { get; } = new();

    public override async Task<bool> FetchAsync(Guid itemId, string videoId, CancellationToken cancellationToken)
    {
        FirstStarted.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        Tried.Enqueue(videoId);
        var ok = !Blocked.Contains(videoId);
        if (ok)
        {
            Directory.CreateDirectory(_store.Settings.Directory);
            await File.WriteAllTextAsync(_store.VideoPath(itemId, videoId), "mp4", cancellationToken);
        }

        _store.Record(itemId, new TrailerRecord(videoId, ok, DateTime.UtcNow, ok ? null : "blocked"));
        if (ok)
        {
            Stored.Add(itemId, cancellationToken);
        }

        return ok;
    }
}

public class TrailerRankingTests
{
    private static TrailerVideo V(string key, string? lang, string type = "Trailer", bool official = true, string at = "2020-01-01")
        => new(key.PadRight(11, '0'), key, type, lang, official, at);

    [Fact]
    public void TheReadersLanguageThenEnglishThenAny()
    {
        var videos = new[] { V("de", "de"), V("en", "en"), V("fr", "fr") };
        Assert.Equal(new[] { V("fr", null).Key, V("en", null).Key, V("de", null).Key }, TrailerRanking.Rank(videos, "fr"));
        Assert.Equal(V("en", null).Key, TrailerRanking.Rank(videos, "it")[0]);
    }

    [Fact]
    public void TrailersBeforeTeasersOfficialAndNewestFirstNoClips()
    {
        var videos = new[]
        {
            V("clip", "fr", "Clip"),
            V("teaser", "fr", "Teaser"),
            V("fan", "fr", official: false, at: "2024-01-01"),
            V("old", "fr", at: "2019-01-01"),
            V("new", "fr", at: "2021-01-01"),
        };
        Assert.Equal(new[] { "new", "old", "fan", "teaser" }.Select(k => k.PadRight(11, '0')), TrailerRanking.Rank(videos, "fr"));
    }

    [Theory]
    [InlineData("pt-BR", "pt")]
    [InlineData("FR", "fr")]
    [InlineData("zh_TW", "zh")]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void LanguageOfATag(string? tag, string? expected) => Assert.Equal(expected, TrailerRanking.Language(tag));
}

public class TrailerStoreTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static TrailerIndex Tmdb(Dictionary<string, string[]> choices)
        => TrailerIndex.Empty with { Source = TrailerIndex.FromTmdb, ChosenAt = DateTime.UtcNow, Choices = choices };

    [Fact]
    public void ALanguageNotRankedYetGetsTheEnglishChoice()
    {
        var index = Tmdb(new() { ["fr"] = ["frfrfrfrfrf"], ["en"] = ["enenenenene"] });
        Assert.Equal(new[] { "frfrfrfrfrf" }, index.CandidatesFor("fr"));
        Assert.Equal(new[] { "enenenenene" }, index.CandidatesFor("de"));
        // the item's own list serves every language
        var own = TrailerIndex.Empty with { Choices = new Dictionary<string, string[]> { [string.Empty] = ["ownownownow"] } };
        Assert.Equal(new[] { "ownownownow" }, own.CandidatesFor("fr"));
    }

    [Fact]
    public void FindsTheReadersStoredTrailer()
    {
        using var f = new TrailerFixture();
        var id = Guid.NewGuid();
        f.Store.Write(id, Tmdb(new() { ["fr"] = ["frfrfrfrfrf", "enenenenene"], ["en"] = ["enenenenene"] }));
        Assert.Null(f.Store.Find(id, "fr"));
        File.WriteAllText(f.Store.VideoPath(id, "enenenenene"), "mp4");
        // the French one is not downloaded yet: nothing stored for French (YouTube plays it meanwhile)
        Assert.Null(f.Store.Find(id, "fr"));
        // it could not be had: the next French choice, the English one
        f.Store.Record(id, new TrailerRecord("frfrfrfrfrf", false, DateTime.UtcNow, "private"));
        Assert.Equal(f.Store.VideoPath(id, "enenenenene"), f.Store.Find(id, "fr"));
        Assert.False(f.Store.LanguageNeeds(id, f.Store.Read(id)!, "fr", DateTime.UtcNow));
        File.WriteAllText(f.Store.VideoPath(id, "frfrfrfrfrf"), "mp4");
        Assert.Equal(f.Store.VideoPath(id, "frfrfrfrfrf"), f.Store.Find(id, "fr"));
        Assert.Equal(f.Store.VideoPath(id, "enenenenene"), f.Store.Find(id, "en"));
    }

    [Fact]
    public void RetriesAFailureOnlyAfterTheWait()
    {
        using var f = new TrailerFixture();
        var id = Guid.NewGuid();
        var failed = DateTime.UtcNow;
        f.Store.Write(id, Tmdb(new() { ["fr"] = ["aaaaaaaaaaa"] }));
        f.Store.Record(id, new TrailerRecord("aaaaaaaaaaa", false, failed, "unavailable"));
        var index = f.Store.Read(id)!;
        Assert.False(f.Store.LanguageNeeds(id, index, "fr", failed.AddDays(6)));
        Assert.True(f.Store.LanguageNeeds(id, index, "fr", failed.AddDays(7)));
    }

    [Fact]
    public void ConvertsTheSingleTrailerStore()
    {
        using var f = new TrailerFixture();
        var id = Guid.NewGuid();
        Directory.CreateDirectory(f.Dir);
        File.WriteAllText(Path.Combine(f.Dir, id.ToString("N") + ".json"), JsonSerializer.Serialize(new TrailerRecord("abcdefghijk", true, DateTime.UtcNow), Web));
        File.WriteAllText(Path.Combine(f.Dir, id.ToString("N") + ".mp4"), "mp4");

        var index = f.Store.Read(id);
        Assert.NotNull(index);
        Assert.True(index.Videos["abcdefghijk"].Stored);
        Assert.True(File.Exists(f.Store.VideoPath(id, "abcdefghijk")));
        Assert.False(File.Exists(Path.Combine(f.Dir, id.ToString("N") + ".mp4")));
        // the choices are made again; a language choosing the old video finds it stored
        Assert.Equal(DateTime.MinValue, index.ChosenAt);
        Assert.Equal(f.Store.VideoPath(id, "abcdefghijk"), f.Store.FirstStored(id, ["abcdefghijk"]));
    }

    [Fact]
    public void DeletePruneAndListStoredIds()
    {
        using var f = new TrailerFixture();
        var id = Guid.NewGuid();
        f.Store.Write(id, TrailerIndex.Empty);
        File.WriteAllText(f.Store.VideoPath(id, "aaaaaaaaaaa"), "mp4");
        File.WriteAllText(f.Store.VideoPath(id, "bbbbbbbbbbb"), "mp4");
        Assert.Contains(id, f.Store.StoredIds());
        Assert.Equal((2, 6L), f.Store.Usage());
        f.Store.Prune(id, ["bbbbbbbbbbb"]);
        Assert.Equal((1, 3L), f.Store.Usage());
        f.Store.Delete(id);
        Assert.Empty(f.Store.StoredIds());
        Assert.Null(f.Store.Read(id));
    }
}

public class TrailerServiceTests
{
    private static Movie MovieWithTrailer(string tmdb = "")
    {
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            RemoteTrailers = new[] { new MediaUrl { Url = "https://www.youtube.com/watch?v=abcdefghijk" } },
        };
        return WithTmdb(movie, tmdb);
    }

    private static Movie WithTmdb(Movie movie, string tmdb)
    {
        if (tmdb.Length > 0)
        {
            movie.SetProviderId(MetadataProvider.Tmdb, tmdb);
        }

        return movie;
    }

    private static Mock<ILibraryManager> Library(params Movie[] movies)
    {
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => movies.FirstOrDefault(m => m.Id.Equals(id)));
        return library;
    }

    private static TrailerService Service(TrailerFixture f, Mock<ILibraryManager> library, TrailerFetcher fetcher, ITrailerVideoSource? videos = null, params string[] languages)
        => new(library.Object, f.Store, fetcher, new FixedLanguages(languages.Length > 0 ? languages : ["en"]), videos ?? new FakeVideos { Known = false }, NullLogger<TrailerService>.Instance) { Pause = TimeSpan.Zero };

    private static CancellationToken Soon() => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    [Fact]
    public async Task EachHouseholdLanguageGetsItsTrailer()
    {
        using var f = new TrailerFixture();
        var movie = MovieWithTrailer("603");
        var videos = new FakeVideos();
        videos.Videos.Add(new("enenenenene", "Official Trailer", "Trailer", "en", true, "2020"));
        videos.Videos.Add(new("frfrfrfrfrf", "Bande-annonce VF", "Trailer", "fr", true, "2020"));
        videos.Videos.Add(new("dedededeede", "Trailer (DE)", "Trailer", "de", true, "2020"));
        var fetcher = new FakeFetcher(f.Store);
        using var service = Service(f, Library(movie), fetcher, videos, "fr", "en");
        await service.StartAsync(CancellationToken.None);
        Assert.True(service.Consider(movie));
        fetcher.Stored.Take(Soon());
        fetcher.Stored.Take(Soon());
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(new[] { "movie/603?fr,en" }, videos.Asked);
        Assert.Equal(new[] { "frfrfrfrfrf", "enenenenene" }, fetcher.Tried);
        Assert.Equal(f.Store.VideoPath(movie.Id, "frfrfrfrfrf"), f.Store.Find(movie.Id, "fr"));
        Assert.Equal(f.Store.VideoPath(movie.Id, "enenenenene"), f.Store.Find(movie.Id, "en"));
        Assert.False(service.Consider(movie));
    }

    [Fact]
    public async Task ALanguageWithoutItsOwnTrailerSharesTheEnglishFile()
    {
        using var f = new TrailerFixture();
        var movie = MovieWithTrailer("603");
        var videos = new FakeVideos();
        videos.Videos.Add(new("enenenenene", "Official Trailer", "Trailer", "en", true, "2020"));
        var fetcher = new FakeFetcher(f.Store);
        using var service = Service(f, Library(movie), fetcher, videos, "fr", "en");
        await service.StartAsync(CancellationToken.None);
        service.Consider(movie);
        fetcher.Stored.Take(Soon());
        await Task.Delay(200);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(new[] { "enenenenene" }, fetcher.Tried);
        Assert.Equal(f.Store.Find(movie.Id, "en"), f.Store.Find(movie.Id, "fr"));
    }

    [Fact]
    public async Task ABlockedTrailerFallsBackToTheNextOneAndTheOldFileGoes()
    {
        using var f = new TrailerFixture();
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            RemoteTrailers = new[] { new MediaUrl { Url = "https://youtu.be/blocked0000" }, new MediaUrl { Url = "https://youtu.be/working0000" } },
        };
        // a file of the single-trailer store that no language plays any more
        Directory.CreateDirectory(f.Dir);
        await File.WriteAllTextAsync(f.Store.VideoPath(movie.Id, "oldoldoldol"), "mp4");
        var fetcher = new FakeFetcher(f.Store) { Blocked = { "blocked0000" } };
        using var service = Service(f, Library(movie), fetcher);
        await service.StartAsync(CancellationToken.None);
        service.Prioritize(movie);
        Assert.Equal(movie.Id, fetcher.Stored.Take(Soon()));
        await Task.Delay(200);
        await service.StopAsync(CancellationToken.None);
        Assert.Equal(new[] { "blocked0000", "working0000" }, fetcher.Tried);
        Assert.False(File.Exists(f.Store.VideoPath(movie.Id, "oldoldoldol")));
        Assert.Equal(f.Store.VideoPath(movie.Id, "working0000"), f.Store.Find(movie.Id, "en"));
    }

    [Fact]
    public async Task HoveredTitlesAreFetchedBeforeTheQueue()
    {
        using var f = new TrailerFixture();
        var movies = Enumerable.Range(0, 4).Select(_ => MovieWithTrailer()).ToArray();
        var fetcher = new FakeFetcher(f.Store, hold: true);
        using var service = Service(f, Library(movies), fetcher);
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.Consider(movies[0]));
        await fetcher.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // while the first downloads: two more queued, then someone hovers the last one
        Assert.True(service.Consider(movies[1]));
        Assert.True(service.Consider(movies[2]));
        Assert.True(service.Prioritize(movies[3]));
        fetcher.Release.SetResult();

        var order = new List<Guid>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (order.Count < 4)
        {
            // waits off the test's thread: xunit v3 runs the test on a pool thread, and blocking it starves the work it waits for
            order.Add(await Task.Run(() => fetcher.Stored.Take(cts.Token)));
        }

        Assert.Equal(new[] { movies[0].Id, movies[3].Id, movies[1].Id, movies[2].Id }, order);
        // stored now: nothing to do any more
        Assert.False(service.Prioritize(movies[3]));
        Assert.False(service.Consider(movies[1]));
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void OnlyMoviesAndSeriesWithATrailerOrATmdbId()
    {
        using var f = new TrailerFixture();
        using var service = Service(f, Library(), new FakeFetcher(f.Store));
        Assert.False(service.Consider(new Movie { Id = Guid.NewGuid() }));
        Assert.True(service.Consider(WithTmdb(new Movie { Id = Guid.NewGuid() }, "603")));
        Assert.False(service.Consider(new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid(), RemoteTrailers = MovieWithTrailer().RemoteTrailers }));
        f.Config.Enabled = false;
        Assert.False(service.Prioritize(MovieWithTrailer()));
    }
}

public class TrailerOrderTests
{
    [Fact]
    public void TheReadersTrailersComeFirstThenTheItemsOwn()
    {
        var index = TrailerIndex.Empty with
        {
            Source = TrailerIndex.FromTmdb,
            Choices = new Dictionary<string, string[]> { ["fr"] = ["frfrfrfrfrf", "enenenenene"] },
            Names = new Dictionary<string, string> { ["frfrfrfrfrf"] = "Bande-annonce VF" },
        };
        var own = new[]
        {
            new MediaUrl { Url = "https://www.youtube.com/watch?v=spotspotspo", Name = "Spot" },
            new MediaUrl { Url = "https://www.youtube.com/watch?v=enenenenene", Name = "Official Trailer" },
        };

        var ordered = TrailerOrderingDtoService.Order(own, index, "fr").ToList();
        Assert.Equal(new[] { "Bande-annonce VF", "Official Trailer", "Spot" }, ordered.Select(t => t.Name));
        Assert.Equal("https://www.youtube.com/watch?v=frfrfrfrfrf", ordered[0].Url);
    }
}
