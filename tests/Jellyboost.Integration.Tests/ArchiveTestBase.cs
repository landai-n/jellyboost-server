using System.Net;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Archive;
using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using Jellyfin.Server.Integration.Tests;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyboost.Integration.Tests;

/// <summary>Shared helpers of the archive tests: temp libraries, fake media, scans, API calls, snapshots.</summary>
public abstract class ArchiveTestBase
{
    protected const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    protected readonly ArchiveFactory _f;
    protected readonly ITestOutputHelper _out;

    protected ArchiveTestBase(ArchiveFactory factory, ITestOutputHelper output)
    {
        _f = factory;
        _out = output;
        // a restart test may have left the process-wide statics on a disposed server
        factory.MakeCurrent();
    }

    protected ILibraryManager Library => _f.Services.GetRequiredService<ILibraryManager>();

    protected ArchiveService Archive => _f.Services.GetRequiredService<ArchiveService>();

    protected ArchiveInventory Inventory => _f.Services.GetRequiredService<ArchiveInventory>();

    // ---------------------------------------------------------------- helpers

    protected async Task<SeriesWorld> SetupSeriesAsync(string libraryName, string show)
    {
        var root = await AddLibraryAsync(libraryName, CollectionTypeOptions.tvshows, "Series", "Season", "Episode");
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var s1 = Enumerable.Range(1, 3).Select(e => Fake(Path.Combine(root, show, "Season 01", $"{show} S01E0{e}.mkv"), 1024 + e)).ToArray();
        var s2 = Enumerable.Range(1, 2).Select(e => Fake(Path.Combine(root, show, "Season 02", $"{show} S02E0{e}.mkv"), 2048 + e)).ToArray();
        await ScanAsync();

        EpisodeRef Ref(string path)
        {
            var e = Assert.IsType<Episode>(Library.FindByPath(path, false));
            return new EpisodeRef(e.Id, e.SeasonId, path);
        }

        var all1 = s1.Select(Ref).ToArray();
        var all2 = s2.Select(Ref).ToArray();
        var series = Assert.IsType<Series>(Library.FindByPath(Path.Combine(root, show), true));
        var seasons = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Season], ParentId = series.Id, DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(true) });
        Assert.Equal(2, seasons.Count);

        // metadata that exists only in the DB / internal metadata path: overviews, streams, images, played state
        var n = 0;
        foreach (var id in all1.Concat(all2).Select(e => e.Id).Concat(seasons.Select(s => s.Id)).Append(series.Id))
        {
            var item = Library.GetItemById(id)!;
            item.Overview = "Overview of " + item.Name + " #" + n++;
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
            await SeedImageAsync(item, "p" + n);
            if (item is Episode)
            {
                await SeedStreamsAsync((Video)item);
            }
        }

        // two episodes watched, so Next Up is S01E03 (which will be archived)
        await PostAsync(client, $"UserPlayedItems/{all1[0].Id}?userId={userId}");
        await PostAsync(client, $"UserPlayedItems/{all1[1].Id}?userId={userId}");
        await PostAsync(client, $"UserFavoriteItems/{all2[0].Id}?userId={userId}");

        var nextUp = await GetAsync(client, $"Shows/NextUp?userId={userId}&seriesId={series.Id}");
        Assert.Contains(all1[2].Id.ToString("N"), nextUp, StringComparison.OrdinalIgnoreCase);

        return new SeriesWorld(client, userId, root, series.Id, all1, all2[1], all1.Concat(all2).Select(e => e.Id).Concat(seasons.Select(s => s.Id)).Append(series.Id).ToArray());
    }

    protected async Task<Dictionary<string, string>> EndpointsAsync(HttpClient client, Guid userId, Guid seriesId)
    {
        var d = new Dictionary<string, string>
        {
            ["Episodes"] = await GetAsync(client, $"Shows/{seriesId}/Episodes?userId={userId}&fields=Overview,ChildCount"),
            ["Seasons"] = await GetAsync(client, $"Shows/{seriesId}/Seasons?userId={userId}&fields=Overview,ChildCount"),
            ["NextUp"] = await GetAsync(client, $"Shows/NextUp?userId={userId}&seriesId={seriesId}"),
            ["NextUpAll"] = await GetAsync(client, $"Shows/NextUp?userId={userId}"),
            ["Series"] = await GetAsync(client, $"Users/{userId}/Items/{seriesId}"),
        };

        using var series = JsonDocument.Parse(d["Series"]);
        var data = series.RootElement.GetProperty("UserData");
        _out.WriteLine($"series UserData: Unplayed={data.GetProperty("UnplayedItemCount")} RecursiveItemCount={series.RootElement.GetProperty("RecursiveItemCount")} ChildCount={series.RootElement.GetProperty("ChildCount")}");
        return d;
    }

    protected Task<string> AddLibraryAsync(string name, CollectionTypeOptions type, params string[] itemTypes)
        => AddLibraryAsync(name, type, null, itemTypes);

    protected async Task<string> AddLibraryAsync(string name, CollectionTypeOptions type, Action<LibraryOptions>? configure, params string[] itemTypes)
    {
        await ClientAsync(); // completes the startup wizard once
        var path = Path.Combine(_f.Sts, name);
        Directory.CreateDirectory(path);
        var options = new LibraryOptions
        {
            PathInfos = [new MediaPathInfo(path)],
            EnableRealtimeMonitor = false,
            TypeOptions = itemTypes.Select(t => new TypeOptions { Type = t, MetadataFetchers = [], ImageFetchers = [] }).ToArray(),
        };
        configure?.Invoke(options);
        await Library.AddVirtualFolder(name, type, options, false);
        return path;
    }

    protected async Task ScanAsync()
    {
        // ValidateMediaLibrary only queues the scheduled task; this is what that task runs
        await ((Emby.Server.Implementations.Library.LibraryManager)Library).ValidateMediaLibraryInternal(new Progress<double>(), CancellationToken.None);
    }

    protected static string Fake(string path, int size)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        new Random(path.GetHashCode(StringComparison.Ordinal)).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    protected Task SeedStreamsAsync(Video video, params MediaStream[] extra)
    {
        var repo = _f.Services.GetRequiredService<IMediaStreamRepository>();
        repo.SaveMediaStreams(
            video.Id,
            [
                new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080, RealFrameRate = 24, IsDefault = true },
                new MediaStream { Index = 1, Type = MediaStreamType.Audio, Codec = "aac", Channels = 2, Language = "eng", IsDefault = true },
                .. extra,
            ],
            CancellationToken.None);
        video.RunTimeTicks = TimeSpan.FromMinutes(42).Ticks;
        video.Container = "mkv";
        return video.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, CancellationToken.None);
    }

    /// <summary>Puts an image into the internal metadata path (STS), as Phase 2 does before archiving.</summary>
    protected async Task<string> SeedImageAsync(BaseItem item, string tag)
    {
        var dir = Path.Combine(_f.Root, "metadata", item.Id.ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "poster-" + tag + ".png");
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(Png));
        item.SetImagePath(ImageType.Primary, 0, new FileSystemMetadata { FullName = path, Exists = true, LastWriteTimeUtc = File.GetLastWriteTimeUtc(path), Length = new FileInfo(path).Length });
        await item.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, CancellationToken.None);
        return path;
    }

    protected async Task<HttpClient> ClientAsync()
    {
        var client = _f.CreateClient();
        _f.Token ??= await AuthHelper.CompleteStartupAsync(client);
        client.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader + $", Token=\"{_f.Token}\"");
        return client;
    }

    protected static async Task<Guid> UserIdAsync(HttpClient client) => (await AuthHelper.GetUserDtoAsync(client)).Id;

    protected static async Task PostAsync(HttpClient client, string url)
    {
        using var response = await client.PostAsync(url, null);
        Assert.True(response.IsSuccessStatusCode, url + " -> " + response.StatusCode);
    }

    protected static async Task<string> GetAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, url + " -> " + response.StatusCode + " " + body);
        return body;
    }

    protected async Task<ItemSnapshot> SnapshotAsync(HttpClient client, Guid userId, Guid id)
    {
        using var dto = JsonDocument.Parse(await GetAsync(client, $"Users/{userId}/Items/{id}"));
        var root = dto.RootElement;
        var item = Library.GetItemById(id)!;
        var data = root.GetProperty("UserData");
        var streams = _f.Services.GetRequiredService<IMediaSourceManager>().GetMediaStreams(id);
        return new ItemSnapshot(
            id,
            item.Path,
            root.GetProperty("Name").GetString(),
            root.TryGetProperty("Overview", out var ov) ? ov.GetString() : null,
            data.GetProperty("Played").GetBoolean(),
            data.GetProperty("IsFavorite").GetBoolean(),
            streams.Count,
            string.Join("|", item.ImageInfos.Select(i => $"{i.Type}:{i.Path}:{i.Width}x{i.Height}:{i.BlurHash}")),
            item.DateLastRefreshed,
            item.RunTimeTicks,
            root.TryGetProperty("ImageTags", out var tags) ? tags.GetRawText() : string.Empty);
    }

    public sealed record ItemSnapshot(Guid Id, string Path, string? Name, string? Overview, bool Played, bool Favorite, int Streams, string Images, DateTime LastRefreshed, long? Runtime, string ImageTags)
    {
        public ItemSnapshot With(string path) => this with { Path = path };
    }

    public sealed record EpisodeRef(Guid Id, Guid SeasonId, string Path);

    public sealed record SeriesWorld(HttpClient Client, Guid UserId, string Root, Guid SeriesId, EpisodeRef[] Season1, EpisodeRef S2E2, Guid[] All);

    /// <summary>Catches plain System.IO reads of LTS that bypass IFileSystem: access times of the files and their directories.</summary>
    public sealed class AtimeWatch : IDisposable
    {
        private readonly Dictionary<string, DateTime> _before = new();

        public AtimeWatch(string file, string root)
            : this([file], root)
        {
        }

        public AtimeWatch(string[] files, string root)
        {
            foreach (var f in files)
            {
                for (var p = f; p.Length >= root.Length; p = Path.GetDirectoryName(p)!)
                {
                    _before[p] = Directory.Exists(p) ? Directory.GetLastAccessTimeUtc(p) : File.GetLastAccessTimeUtc(f);
                }
            }
        }

        public int Changes { get; private set; }

        public void AssertUntouched()
        {
            var changed = _before.Where(kv => (Directory.Exists(kv.Key) ? Directory.GetLastAccessTimeUtc(kv.Key) : File.GetLastAccessTimeUtc(kv.Key)) != kv.Value).Select(kv => kv.Key).ToList();
            Changes = changed.Count;
            Assert.True(Changes == 0, "atime changed: " + string.Join(", ", changed));
        }

        public void Dispose()
        {
        }
    }
}
