using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Languages;
using Jellyboost.Languages.Images;
using Jellyboost.Languages.Tmdb;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>TMDB's images as the tests script them: image lists per title (and season), files per rendition. Counts the downloads.</summary>
public sealed class FakeTmdbImages : ITmdbImageSource
{
    /// <summary>A red 1x1 PNG: the image in another language in the tests.</summary>
    public const string RedPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC";

    public ConcurrentDictionary<(string Kind, int Id, int? Season), TmdbImageSet> Sets { get; } = new();

    public ConcurrentDictionary<string, byte[]> Files { get; } = new();

    public ConcurrentQueue<string> Downloads { get; } = new();

    public Task<TmdbImageSet?> GetImagesAsync(string kind, int tmdbId, int? seasonNumber, IReadOnlyCollection<string> languages, CancellationToken ct)
        => Task.FromResult(Sets.TryGetValue((kind, tmdbId, seasonNumber), out var set)
            ? new TmdbImageSet(Only(set.Posters, languages), Only(set.Logos, languages), Only(set.Backdrops, languages))
            : null);

    public Task<byte[]?> DownloadAsync(string size, string filePath, CancellationToken ct)
    {
        Downloads.Enqueue(size + filePath);
        return Task.FromResult(Files.TryGetValue(filePath, out var bytes) ? bytes : null);
    }

    // include_image_language: only those languages come back
    private static TmdbImage[] Only(IReadOnlyList<TmdbImage> images, IReadOnlyCollection<string> languages)
        => images.Where(i => i.Language is not null && languages.Contains(i.Language)).ToArray();
}

/// <summary>Picking the image in a language, without a server.</summary>
public sealed class LanguageImagePickTests
{
    [Fact]
    public void Pick_ExactLanguageBestVotedNoSvg()
    {
        TmdbImage[] logos =
        [
            new("/fr.png", "fr", 9, 50, 500, 200),
            new("/en-low.png", "en", 5, 100, 500, 200),
            new("/en.svg", "en", 9, 10, 500, 200),
            new("/en-high.png", "en", 7, 1, 500, 200),
            new("/en-high-more.png", "en", 7, 3, 500, 200),
            new("/none.png", null, 10, 100, 500, 200),
        ];
        Assert.Equal("/en-high-more.png", LanguageImageFetcher.Pick(logos, "en")?.FilePath);
        Assert.Equal("/fr.png", LanguageImageFetcher.Pick(logos, "fr")?.FilePath);
        Assert.Equal("/fr.png", LanguageImageFetcher.Pick([new("/fr.png", "fr", 1, 1, 1, 1)], "fr-CA")?.FilePath); // TMDB has no regions on images
        Assert.Null(LanguageImageFetcher.Pick(logos, "de"));
    }

    [Fact]
    public void Renditions_AreSized()
    {
        Assert.Equal("w780", LanguageImageFetcher.RenditionOf(ImageType.Primary).Size);
        Assert.Equal("w1280", LanguageImageFetcher.RenditionOf(ImageType.Thumb).Size);
        Assert.Equal("w500", LanguageImageFetcher.RenditionOf(ImageType.Logo).Size);
    }
}

/// <summary>
/// Images in a person's metadata language: a French movie library read in English gets the English poster, logo and thumb
/// from TMDB (sized renditions), with "jbl" tags in its DTO; the image endpoint serves them for those tags only.
/// </summary>
[Collection("Archive")]
public sealed class LanguageImagesTests : ArchiveTestBase, IClassFixture<LanguagesFactory>
{
    private const int TmdbId = 862;

    private readonly LanguagesFactory _lf;

    public LanguageImagesTests(LanguagesFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
        _lf = factory;
    }

    private UserLanguageStore Users => _f.Services.GetRequiredService<UserLanguageStore>();

    private LanguageImageIndex Index => _f.Services.GetRequiredService<LanguageImageIndex>();

    [Fact]
    public async Task English_GetsTheEnglishImages_LibraryUserTheLibraryOnes()
    {
        var client = await ClientAsync();
        var userId = await UserIdAsync(client);
        var images = _lf.Images;
        var red = Convert.FromBase64String(FakeTmdbImages.RedPng);
        images.Sets[("movie", TmdbId, null)] = new TmdbImageSet(
            [new("/poster-fr.jpg", "fr", 9, 10, 2000, 3000), new("/poster-en-2.png", "en", 5, 3, 2000, 3000), new("/poster-en.png", "en", 8, 3, 2000, 3000)],
            [new("/logo-en.svg", "en", 9, 1, 800, 300), new("/logo-en.png", "en", 6, 1, 400, 150)],
            [new("/thumb-en.png", "en", 7, 2, 3840, 2160)]);
        images.Files["/poster-en.png"] = red;
        images.Files["/logo-en.png"] = red;
        images.Files["/thumb-en.png"] = red;

        var films = await AddLibraryAsync("Films FR images", CollectionTypeOptions.movies, o => o.PreferredMetadataLanguage = "fr", "Movie");
        Fake(Path.Combine(films, "Toy Story (1995)", "Toy Story (1995).mkv"), 2048);
        await ScanAsync();
        var movie = Library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie], Recursive = true })
            .OfType<Movie>().Single(m => m.Path.Contains("Toy Story", StringComparison.Ordinal));
        movie.SetProviderId(MetadataProvider.Tmdb, TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await movie.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
        await SeedImageAsync(movie, "library");
        var library = await File.ReadAllBytesAsync(movie.GetImagePath(ImageType.Primary, 0));

        LanguageImageGate.Current = Index; // another test server of this process may have plugged its own
        try
        {
            // what the queue and the nightly task do
            var fetcher = _f.Services.GetRequiredService<TranslationFetcher>();
            var fresh = Library.GetItemById(movie.Id)!;
            Assert.Equal(["en"], fetcher.Missing(fresh, ["en", "fr"], TranslationFetcher.MaxAge));
            await fetcher.FetchAsync(fresh, ["en"], CancellationToken.None);
            Assert.Empty(fetcher.Missing(fresh, ["en"], TranslationFetcher.MaxAge));
            Assert.Equal(["w780/poster-en.png", "w500/logo-en.png", "w1280/thumb-en.png"], images.Downloads.ToArray());
            var poster = Index.GetImage(movie.Id, "en", ImageType.Primary)!;
            Assert.Equal((780, 1170), (poster.Width, poster.Height));

            // the library user: the library tag and image
            var libraryTag = await PrimaryTagAsync(client, userId, movie.Id);
            Assert.False(libraryTag.StartsWith(LanguageImageGate.TagPrefix, StringComparison.Ordinal));

            // the English user: the English tags, the English image for them
            await Users.SetAsync(userId, "en", [], CancellationToken.None);
            using (var dto = JsonDocument.Parse(await GetAsync(client, $"Users/{userId}/Items/{movie.Id}")))
            {
                var tags = dto.RootElement.GetProperty("ImageTags");
                Assert.StartsWith("jblen_", tags.GetProperty("Primary").GetString(), StringComparison.Ordinal);
                Assert.StartsWith("jblen_", tags.GetProperty("Logo").GetString(), StringComparison.Ordinal);
                Assert.StartsWith("jblen_", tags.GetProperty("Thumb").GetString(), StringComparison.Ordinal);
            }

            var englishTag = await PrimaryTagAsync(client, userId, movie.Id);
            Assert.Equal(poster.Tag, englishTag);
            Assert.Equal(red, await ImageAsync(client, $"Items/{movie.Id}/Images/Primary?tag={englishTag}"));
            Assert.Equal(library, await ImageAsync(client, $"Items/{movie.Id}/Images/Primary?tag={libraryTag}"));

            // resized: a cache entry of its own, not the library image's
            var resizedEnglish = await ImageAsync(client, $"Items/{movie.Id}/Images/Primary?tag={englishTag}&fillWidth=40&quality=90");
            var resizedLibrary = await ImageAsync(client, $"Items/{movie.Id}/Images/Primary?tag={libraryTag}&fillWidth=40&quality=90");
            Assert.NotEqual(resizedLibrary, resizedEnglish);
            Assert.Equal(resizedEnglish, await ImageAsync(client, $"Items/{movie.Id}/Images/Primary?tag={englishTag}&fillWidth=40&quality=90"));

            // unknown or stale tags: the library image
            Assert.Equal(library, await ImageAsync(client, $"Items/{movie.Id}/Images/Primary?tag=jblen_0123456789abcdef"));
            Assert.Equal(library, await ImageAsync(client, $"Items/{movie.Id}/Images/Primary?tag=jblde_{englishTag[6..]}"));

            // a fetch again keeps the file and the tag when TMDB's choice did not change
            await fetcher.FetchAsync(fresh, ["en"], CancellationToken.None);
            Assert.Equal(3, images.Downloads.Count);
            Assert.Equal(englishTag, Index.GetImage(movie.Id, "en", ImageType.Primary)?.Tag);

            // removed from the library: rows and files go
            var folder = Index.FolderOf(movie.Id);
            Assert.True(Directory.Exists(folder));
            Library.DeleteItem(movie, new DeleteOptions { DeleteFileLocation = false }, true);
            for (var i = 0; i < 50 && (Index.Get(movie.Id, "en", ImageType.Primary) is not null || Directory.Exists(folder)); i++)
            {
                await Task.Delay(100);
            }

            Assert.Null(Index.Get(movie.Id, "en", ImageType.Primary));
            Assert.False(Directory.Exists(folder));
        }
        finally
        {
            await Users.SetAsync(userId, null, [], CancellationToken.None);
        }
    }

    private static async Task<string> PrimaryTagAsync(HttpClient client, Guid userId, Guid itemId)
    {
        using var dto = JsonDocument.Parse(await GetAsync(client, $"Users/{userId}/Items/{itemId}"));
        return dto.RootElement.GetProperty("ImageTags").GetProperty("Primary").GetString()!;
    }

    private static async Task<byte[]> ImageAsync(HttpClient client, string url)
    {
        using var res = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadAsByteArrayAsync();
    }
}
