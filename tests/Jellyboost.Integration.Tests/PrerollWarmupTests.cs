using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyboost.Archive;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>Intro provider whose answer a test sets: the intros of every item are the given library items.</summary>
public sealed class TestIntroProvider : IIntroProvider
{
    public Guid[] Intros { get; set; } = [];

    public string Name => "Test intros";

    public Task<IEnumerable<IntroInfo>> GetIntros(BaseItem item, User user)
        => Task.FromResult<IEnumerable<IntroInfo>>(Intros.Where(i => !i.Equals(item.Id)).Select(i => new IntroInfo { ItemId = i }).ToArray());

}

/// <summary>
/// Wraps the real subtitle encoder: records the extraction the warm-up asks for and replaces it with a cache file written under
/// the real cache key (the test host has no ffmpeg). Everything else, in particular GetSubtitles, is the real code.
/// </summary>
public sealed class RecordingSubtitleEncoder : ISubtitleEncoder
{
    private readonly ISubtitleEncoder _inner;
    private readonly IPathManager _paths;
    private int _calls;

    public RecordingSubtitleEncoder(ISubtitleEncoder inner, IPathManager paths)
    {
        _inner = inner;
        _paths = paths;
    }

    public const string CachedText = "1\n00:00:01,000 --> 00:00:02,000\nExtracted during the intro\n\n";

    public int Calls => Volatile.Read(ref _calls);

    public ConcurrentQueue<string> Sources { get; } = new();

    /// <summary>Gets or sets a gate the extraction waits on (until cancelled) to test cancellation.</summary>
    public TaskCompletionSource? Hold { get; set; }

    public TaskCompletionSource Entered { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<Stream> GetSubtitles(BaseItem item, string mediaSourceId, int subtitleStreamIndex, string outputFormat, long startTimeTicks, long endTimeTicks, bool preserveOriginalTimestamps, CancellationToken cancellationToken)
        => _inner.GetSubtitles(item, mediaSourceId, subtitleStreamIndex, outputFormat, startTimeTicks, endTimeTicks, preserveOriginalTimestamps, cancellationToken);

    public Task<string> GetSubtitleFileCharacterSet(MediaStream subtitleStream, string language, MediaSourceInfo mediaSource, CancellationToken cancellationToken)
        => _inner.GetSubtitleFileCharacterSet(subtitleStream, language, mediaSource, cancellationToken);

    public Task<string> GetSubtitleFilePath(MediaStream subtitleStream, MediaSourceInfo mediaSource, CancellationToken cancellationToken)
        => _inner.GetSubtitleFilePath(subtitleStream, mediaSource, cancellationToken);

    public async Task ExtractAllExtractableSubtitles(MediaSourceInfo mediaSource, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        Sources.Enqueue(mediaSource.Id);
        Entered.TrySetResult();
        if (Hold is { } hold)
        {
            await hold.Task.WaitAsync(cancellationToken);
        }

        foreach (var s in mediaSource.MediaStreams.Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal))
        {
            var path = _paths.GetSubtitlePath(mediaSource.Id, s.Index, ".srt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, CachedText, cancellationToken);
        }
    }
}

public sealed class PrerollFactory : ArchiveFactory
{
    public TestIntroProvider Intros { get; } = new();

    public RecordingSubtitleEncoder? Encoder { get; private set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            var original = services.Last(d => d.ServiceType == typeof(ISubtitleEncoder));
            services.AddSingleton<ISubtitleEncoder>(sp =>
            {
                var inner = original.ImplementationFactory is not null
                    ? (ISubtitleEncoder)original.ImplementationFactory(sp)
                    : original.ImplementationInstance as ISubtitleEncoder ?? (ISubtitleEncoder)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!);
                return Encoder = new RecordingSubtitleEncoder(inner, sp.GetRequiredService<IPathManager>());
            });
        });
    }
}

/// <summary>The intro of a title warms the title up: subtitles into the cache, the file start into the page cache, the archive disk awake.</summary>
[Collection("Archive")]
public sealed class PrerollWarmupTests : ArchiveTestBase, IClassFixture<PrerollFactory>, IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly PrerollFactory _p;

    public PrerollWarmupTests(PrerollFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
        _p = factory;
    }

    private PrerollWarmup Warmup => _f.Services.GetRequiredService<PrerollWarmup>();

    private ArchiveTriggers Triggers => _f.Services.GetRequiredService<ArchiveTriggers>();

    public async Task InitializeAsync()
    {
        await ClientAsync();

        // the intro providers come from plugin exports, not DI: set them on the library manager
        var lib = (Emby.Server.Implementations.Library.LibraryManager)Library;
        typeof(Emby.Server.Implementations.Library.LibraryManager)
            .GetProperty("IntroProviders", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(lib, new IIntroProvider[] { _p.Intros });
        _p.Intros.Intros = [];
        _p.Encoder!.Hold = null;
        _f.Options.PrerollWarmupEnabled = true;
        _f.Options.PrerollExtractSubtitles = true;
        _f.Options.PrerollStsHeadBytes = 16L * 1024 * 1024;
        _f.Options.PrerollDebounce = TimeSpan.FromMinutes(2);
    }

    public Task DisposeAsync()
    {
        _f.Options.PrewarmBytes = 0;
        _f.Options.LtsAwakeWindow = TimeSpan.FromMinutes(5);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task IntrosRequest_ForAnStsMovie_ExtractsEmbeddedSubtitlesAndReadsTheFileStart_BeforeTheSubtitleRequest()
    {
        var (movie, intro) = await SetupAsync("pr-sts", "Pre Roll Sts (2020)", 300_000, embeddedSubtitle: true);
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var before = Warmup.Results.Count;
        var calls = _p.Encoder!.Calls;

        var intros = await GetIntrosAsync(client, userId, movie.Id);
        Assert.Equal(intro.Id, intros.Single());
        await WaitUntilAsync(() => Warmup.Results.Count > before, "the warm-up to finish");

        var result = Warmup.Results.Last(r => r.ItemId.Equals(movie.Id));
        Assert.False(result.Archived);
        Assert.False(result.Cancelled);
        Assert.Equal(1, result.SubtitleStreams);
        Assert.Equal(300_000, result.HeadBytes);
        Assert.Equal(calls + 1, _p.Encoder.Calls);
        Assert.Contains(movie.Id.ToString("N"), _p.Encoder.Sources);
        var cached = _f.Services.GetRequiredService<IPathManager>().GetSubtitlePath(movie.Id.ToString("N"), 2, ".srt");
        Assert.Equal(RecordingSubtitleEncoder.CachedText, await File.ReadAllTextAsync(cached));
        var written = File.GetLastWriteTimeUtc(cached);

        // the request after the intro is a cache hit: it serves the extracted file and extracts nothing
        var text = await GetAsync(client, $"Videos/{movie.Id}/{movie.Id:N}/Subtitles/2/Stream.srt");
        Assert.Contains("Extracted during the intro", text, StringComparison.Ordinal);
        Assert.Equal(calls + 1, _p.Encoder.Calls);
        Assert.Equal(written, File.GetLastWriteTimeUtc(cached));
    }

    [Fact]
    public async Task IntrosRequest_ForAnArchivedMovie_RunsThePrewarm_AndReadsNothingElseOnLts()
    {
        var (movie, _) = await SetupAsync("pr-lts", "Pre Roll Lts (2020)", 300_000, embeddedSubtitle: true);
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(movie.Path, Path.GetDirectoryName(Path.GetDirectoryName(movie.Path))!, [movie.Id]), CancellationToken.None);
        _f.Options.PrewarmBytes = 64 * 1024;
        _f.Options.LtsAwakeWindow = TimeSpan.FromMilliseconds(100);
        await Task.Delay(300);
        var before = Warmup.Results.Count;
        var calls = _p.Encoder!.Calls;
        _f.Log.Reset();

        using var atime = new AtimeWatch(row.LtsPath, _f.Lts);
        _ = await GetIntrosAsync(client, userId, movie.Id);
        await WaitUntilAsync(() => Warmup.Results.Count > before, "the warm-up to finish");

        var result = Warmup.Results.Last(r => r.ItemId.Equals(movie.Id));
        Assert.True(result.Archived);
        Assert.Equal(0, result.HeadBytes);
        Assert.Equal(0, result.SubtitleStreams);
        Assert.Equal(calls, _p.Encoder.Calls); // an archived file is never extracted from here: that would read all of it
        Assert.Equal(0, _f.Log.Probes);
        Assert.Contains(row.LtsPath, Triggers.Prewarmed); // the same prewarm the details page runs
        Assert.ThrowsAny<Exception>(atime.AssertUntouched); // and it did read the file
    }

    [Fact]
    public async Task NoIntros_DoNothing()
    {
        var (movie, _) = await SetupAsync("pr-none", "Pre Roll None (2020)", 100_000, embeddedSubtitle: true);
        _p.Intros.Intros = [];
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var before = Warmup.Results.Count;
        var calls = _p.Encoder!.Calls;

        Assert.Empty(await GetIntrosAsync(client, userId, movie.Id));
        await Task.Delay(500);

        Assert.Equal(before, Warmup.Results.Count);
        Assert.Equal(calls, _p.Encoder.Calls);
        Assert.Equal(0, Warmup.Active);
    }

    [Fact]
    public async Task RepeatedIntrosRequests_RunOneWarmup()
    {
        var (movie, _) = await SetupAsync("pr-dup", "Pre Roll Dup (2020)", 100_000, embeddedSubtitle: true);
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var before = Warmup.Results.Count;
        var calls = _p.Encoder!.Calls;

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => GetIntrosAsync(client, userId, movie.Id)));
        await WaitUntilAsync(() => Warmup.Results.Count > before, "the warm-up to finish");
        _ = await GetIntrosAsync(client, userId, movie.Id);
        await Task.Delay(500);

        Assert.Equal(before + 1, Warmup.Results.Count);
        Assert.Equal(calls + 1, _p.Encoder.Calls);
    }

    [Fact]
    public async Task Disabled_DoesNothing()
    {
        var (movie, _) = await SetupAsync("pr-off", "Pre Roll Off (2020)", 100_000, embeddedSubtitle: true);
        _f.Options.PrerollWarmupEnabled = false;
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var before = Warmup.Results.Count;

        _ = await GetIntrosAsync(client, userId, movie.Id);
        await Task.Delay(500);

        Assert.Equal(before, Warmup.Results.Count);
    }

    [Fact]
    public async Task PlayingSomethingElse_CancelsTheWarmup_ButTheIntroAndTheTitleDoNot()
    {
        var (movie, intro) = await SetupAsync("pr-cancel", "Pre Roll Cancel (2020)", 100_000, embeddedSubtitle: true);
        var other = (await SetupAsync("pr-other", "Pre Roll Other (2020)", 100_000, embeddedSubtitle: false)).Movie;
        _p.Intros.Intros = [intro.Id];
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        _p.Encoder!.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _p.Encoder.Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = Warmup.Results.Count;

        _ = await GetIntrosAsync(client, userId, movie.Id);
        await _p.Encoder.Entered.Task.WaitAsync(Timeout);
        Assert.Equal(1, Warmup.Active);

        // the intro starting is what we expect: the warm-up goes on
        await PostPlaybackAsync(client, "Sessions/Playing", intro.Id);
        await Task.Delay(300);
        Assert.Equal(1, Warmup.Active);

        // the user picks another title instead
        await PostPlaybackAsync(client, "Sessions/Playing", other.Id);
        await WaitUntilAsync(() => Warmup.Results.Count > before, "the warm-up to be cancelled");
        Assert.True(Warmup.Results.Last(r => r.ItemId.Equals(movie.Id)).Cancelled);
        Assert.Equal(0, Warmup.Active);
        Assert.False(File.Exists(_f.Services.GetRequiredService<IPathManager>().GetSubtitlePath(movie.Id.ToString("N"), 2, ".srt")));
        await PostPlaybackAsync(client, "Sessions/Playing/Stopped", other.Id);
        await PostPlaybackAsync(client, "Sessions/Playing/Stopped", intro.Id);
    }

    // ---------------------------------------------------------------- helpers

    private async Task<(Movie Movie, Movie Intro)> SetupAsync(string library, string title, int size, bool embeddedSubtitle)
    {
        var root = await AddLibraryAsync(library, CollectionTypeOptions.movies, "Movie");
        var introTitle = title + " Intro";
        var path = Fake(Path.Combine(root, title, title + ".mkv"), size);
        var introPath = Fake(Path.Combine(root, introTitle, introTitle + ".mkv"), 20_000);
        await ScanAsync();
        var movie = Assert.IsType<Movie>(Library.FindByPath(path, false));
        var intro = Assert.IsType<Movie>(Library.FindByPath(introPath, false));
        await SeedStreamsAsync(
            movie,
            embeddedSubtitle ? [new MediaStream { Index = 2, Type = MediaStreamType.Subtitle, Codec = "srt", IsExternal = false, Language = "eng" }] : []);
        await SeedStreamsAsync(intro);
        _p.Intros.Intros = [intro.Id];
        return (movie, intro);
    }

    private static async Task<Guid[]> GetIntrosAsync(HttpClient client, Guid userId, Guid itemId)
    {
        var json = JsonDocument.Parse(await GetAsync(client, $"Items/{itemId}/Intros?userId={userId}")).RootElement;
        return json.GetProperty("Items").EnumerateArray().Select(i => Guid.Parse(i.GetProperty("Id").GetString()!)).ToArray();
    }

    private static async Task PostPlaybackAsync(HttpClient client, string url, Guid itemId)
    {
        var body = new StringContent(JsonSerializer.Serialize(new { ItemId = itemId, MediaSourceId = itemId.ToString("N"), PlaySessionId = "play-" + itemId.ToString("N"), PositionTicks = 0, CanSeek = true }), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(url, body);
        Assert.True(response.IsSuccessStatusCode, url + " -> " + response.StatusCode);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("Timed out waiting for " + what);
    }
}
