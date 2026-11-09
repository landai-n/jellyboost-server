using System.Collections.Concurrent;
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

    public void Dispose() => Directory.Delete(Root, true);
}

public class TrailerStoreTests
{
    [Fact]
    public void NeedsAYouTubeTrailerNotStoredYet()
    {
        using var f = new TrailerFixture();
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        Assert.False(f.Store.Needs(id, null, now));
        Assert.True(f.Store.Needs(id, "abcdefghijk", now));

        f.Store.Write(id, new TrailerRecord("abcdefghijk", true, now));
        File.WriteAllText(f.Store.VideoPath(id), "mp4");
        Assert.False(f.Store.Needs(id, "abcdefghijk", now));
        // the item's first trailer changed: fetch the new one
        Assert.True(f.Store.Needs(id, "zzzzzzzzzzz", now));
        // the file went missing
        File.Delete(f.Store.VideoPath(id));
        Assert.True(f.Store.Needs(id, "abcdefghijk", now));
    }

    [Fact]
    public void RetriesAFailureOnlyAfterTheWait()
    {
        using var f = new TrailerFixture();
        var id = Guid.NewGuid();
        var failed = DateTime.UtcNow;
        f.Store.Write(id, new TrailerRecord("abcdefghijk", false, failed, "unavailable"));
        Assert.False(f.Store.Needs(id, "abcdefghijk", failed.AddDays(6)));
        Assert.True(f.Store.Needs(id, "abcdefghijk", failed.AddDays(7)));
    }

    [Fact]
    public void DeleteAndListStoredIds()
    {
        using var f = new TrailerFixture();
        var id = Guid.NewGuid();
        f.Store.Write(id, new TrailerRecord("abcdefghijk", true, DateTime.UtcNow));
        File.WriteAllText(f.Store.VideoPath(id), "mp4");
        Assert.Contains(id, f.Store.StoredIds());
        Assert.Equal((1, 3L), f.Store.Usage());
        f.Store.Delete(id);
        Assert.Empty(f.Store.StoredIds());
    }
}

public class TrailerServiceTests
{
    private sealed class RecordingFetcher : TrailerFetcher
    {
        private readonly TrailerStore _store;

        public RecordingFetcher(TrailerStore store)
            : base(store, Mock.Of<IMediaEncoder>(), new ProcessRunner(), NullLogger<TrailerFetcher>.Instance)
        {
            _store = store;
        }

        public BlockingCollection<Guid> Fetched { get; } = new();

        public TaskCompletionSource FirstStarted { get; } = new();

        public TaskCompletionSource Release { get; } = new();

        public override async Task<bool> FetchAsync(Guid itemId, string videoId, CancellationToken cancellationToken)
        {
            FirstStarted.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            _store.Write(itemId, new TrailerRecord(videoId, true, DateTime.UtcNow));
            await File.WriteAllTextAsync(_store.VideoPath(itemId), "mp4", cancellationToken);
            Fetched.Add(itemId, cancellationToken);
            return true;
        }
    }

    private static Movie MovieWithTrailer() => new()
    {
        Id = Guid.NewGuid(),
        RemoteTrailers = new[] { new MediaUrl { Url = "https://www.youtube.com/watch?v=abcdefghijk" } },
    };

    [Fact]
    public async Task HoveredTitlesAreFetchedBeforeTheQueue()
    {
        using var f = new TrailerFixture();
        var movies = Enumerable.Range(0, 4).Select(_ => MovieWithTrailer()).ToArray();
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => movies.FirstOrDefault(m => m.Id.Equals(id)));
        var fetcher = new RecordingFetcher(f.Store);
        using var service = new TrailerService(library.Object, f.Store, fetcher, NullLogger<TrailerService>.Instance) { Pause = TimeSpan.Zero };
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
            order.Add(fetcher.Fetched.Take(cts.Token));
        }

        Assert.Equal(new[] { movies[0].Id, movies[3].Id, movies[1].Id, movies[2].Id }, order);
        // stored now: nothing to do any more
        Assert.False(service.Prioritize(movies[3]));
        Assert.False(service.Consider(movies[1]));
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void OnlyMoviesAndSeriesWithAYouTubeTrailer()
    {
        using var f = new TrailerFixture();
        using var service = new TrailerService(Mock.Of<ILibraryManager>(), f.Store, new RecordingFetcher(f.Store), NullLogger<TrailerService>.Instance);
        Assert.False(service.Consider(new Movie { Id = Guid.NewGuid() }));
        Assert.False(service.Consider(new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid(), RemoteTrailers = MovieWithTrailer().RemoteTrailers }));
        f.Config.Enabled = false;
        Assert.False(service.Prioritize(MovieWithTrailer()));
    }
}
