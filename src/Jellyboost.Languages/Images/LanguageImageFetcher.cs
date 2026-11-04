using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyboost.Abstractions;
using Jellyboost.Data.Entities;
using Jellyboost.Languages.Tmdb;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Languages.Images;

/// <summary>
/// Downloads, for a movie, series or season, the images with text on them in each wanted language: the poster, and for movies
/// and series the logo and the thumb (a backdrop with a title). One TMDB call per item for all the languages; the best image is
/// the one exactly in that language with the highest vote average, then vote count. Sized renditions, not the originals
/// (posters w780, thumbs w1280, logos w500): about 0.3 to 0.5 MB per title and language. An image already downloaded is
/// kept as long as TMDB's choice does not change.
/// </summary>
public sealed class LanguageImageFetcher
{
    private static readonly ImageType[] TitleTypes = [ImageType.Primary, ImageType.Logo, ImageType.Thumb];
    private static readonly ImageType[] SeasonTypes = [ImageType.Primary];

    private readonly ITmdbImageSource _tmdb;
    private readonly LanguageImageIndex _index;
    private readonly IImageProcessor _images;
    private readonly ILogger<LanguageImageFetcher> _logger;

    /// <summary>Initializes a new instance of the <see cref="LanguageImageFetcher"/> class.</summary>
    /// <param name="tmdb">The TMDB images.</param>
    /// <param name="index">The per-language images.</param>
    /// <param name="images">The image processor (blurhash).</param>
    /// <param name="logger">The logger.</param>
    public LanguageImageFetcher(ITmdbImageSource tmdb, LanguageImageIndex index, IImageProcessor images, ILogger<LanguageImageFetcher> logger)
    {
        _tmdb = tmdb;
        _index = index;
        _images = images;
        _logger = logger;
    }

    /// <summary>Whether an item's images in a language were never fetched, or longer ago than <paramref name="since"/>.</summary>
    /// <param name="item">A movie, series or season.</param>
    /// <param name="language">The wanted language.</param>
    /// <param name="since">The oldest acceptable fetch (UTC).</param>
    /// <returns>True when the images should be fetched.</returns>
    public bool IsMissing(BaseItem item, string language, DateTime since)
        => item is Movie or Series or Season && (_index.Get(item.Id, language, ImageType.Primary) is not { } row || row.FetchedAt < since);

    /// <summary>Fetches the images of an item in some languages and saves them. Never throws but on cancellation: images are a bonus.</summary>
    /// <param name="item">A movie, series or season (other items are ignored).</param>
    /// <param name="languages">The wanted languages, other than the item's library language.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of images in a language the item now has.</returns>
    public async Task<int> FetchAsync(BaseItem item, IReadOnlyList<string> languages, CancellationToken ct)
    {
        try
        {
            return await FetchCoreAsync(item, languages, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Could not fetch the images in {Languages} of {Name} ({Item}): {Message}", string.Join(", ", languages), item.Name, item.Id, ex.Message);
            return 0;
        }
    }

    /// <summary>Picks the best image exactly in a language: highest vote average, then vote count. SVG logos are skipped.</summary>
    /// <param name="images">TMDB's images of one kind.</param>
    /// <param name="language">The wanted language (<c>pt-BR</c> matches TMDB's <c>pt</c>).</param>
    /// <returns>The image, or null.</returns>
    public static TmdbImage? Pick(IEnumerable<TmdbImage> images, string language)
    {
        var iso = IsoOf(language);
        return images
            .Where(i => string.Equals(i.Language, iso, StringComparison.OrdinalIgnoreCase))
            .Where(i => !i.FilePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.VoteAverage)
            .ThenByDescending(i => i.VoteCount)
            .FirstOrDefault();
    }

    /// <summary>The TMDB rendition downloaded for an image type, and its width.</summary>
    /// <param name="type">The image type.</param>
    /// <returns>The size name and its width.</returns>
    public static (string Size, int Width) RenditionOf(ImageType type) => type switch
    {
        ImageType.Logo => ("w500", 500),
        ImageType.Thumb => ("w1280", 1280),
        _ => ("w780", 780),
    };

    private static string IsoOf(string language)
    {
        var dash = language.IndexOf('-', StringComparison.Ordinal);
        return (dash < 0 ? language : language[..dash]).ToLowerInvariant();
    }

    private static int? TmdbId(BaseItem? item)
        => item is not null && item.TryGetProviderId(MetadataProvider.Tmdb, out var id) && int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private async Task<int> FetchCoreAsync(BaseItem item, IReadOnlyList<string> languages, CancellationToken ct)
    {
        if (languages.Count == 0)
        {
            return 0;
        }

        var (kind, tmdbId, season, types) = item switch
        {
            Movie => ("movie", TmdbId(item), (int?)null, TitleTypes),
            Series => ("tv", TmdbId(item), null, TitleTypes),
            Season s => ("tv", TmdbId(s.Series), s.IndexNumber, SeasonTypes),
            _ => (string.Empty, null, null, []),
        };
        if (tmdbId is not { } id || (item is Season && season is null))
        {
            return 0;
        }

        var set = await _tmdb.GetImagesAsync(kind, id, season, languages.Select(IsoOf).Distinct().ToArray(), ct).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var rows = new List<ItemLanguageImage>();
        foreach (var language in languages)
        {
            foreach (var type in types)
            {
                var candidates = type switch
                {
                    ImageType.Logo => set?.Logos,
                    ImageType.Thumb => set?.Backdrops,
                    _ => set?.Posters,
                } ?? [];
                rows.Add(await RowAsync(item.Id, language, type, Pick(candidates, language), now, ct).ConfigureAwait(false));
            }
        }

        await _index.SaveAsync(rows, ct).ConfigureAwait(false);
        return rows.Count(r => r.Path is not null);
    }

    private async Task<ItemLanguageImage> RowAsync(Guid itemId, string language, ImageType type, TmdbImage? best, DateTime now, CancellationToken ct)
    {
        var previous = _index.Get(itemId, language, type);
        var row = new ItemLanguageImage { ItemId = itemId, Language = language, ImageType = (int)type, FetchedAt = now };
        if (best is null)
        {
            Delete(previous?.Path);
            return row;
        }

        if (previous is { Path: { } kept } && previous.SourcePath == best.FilePath && File.Exists(kept))
        {
            row.SourcePath = previous.SourcePath;
            row.Path = previous.Path;
            row.Tag = previous.Tag;
            row.Width = previous.Width;
            row.Height = previous.Height;
            row.BlurHash = previous.BlurHash;
            row.DownloadedAt = previous.DownloadedAt;
            return row;
        }

        var (size, width) = RenditionOf(type);
        var bytes = await _tmdb.DownloadAsync(size, best.FilePath, ct).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
        {
            Delete(previous?.Path);
            return row;
        }

        var folder = _index.FolderOf(itemId);
        Directory.CreateDirectory(folder);
        var extension = Path.GetExtension(best.FilePath);
        var path = Path.Combine(folder, $"{language}-{type.ToString().ToLowerInvariant()}{(string.IsNullOrEmpty(extension) ? ".jpg" : extension.ToLowerInvariant())}");
        var temp = path + ".tmp";
        await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
        File.Move(temp, path, true);
        if (previous?.Path is { } old && !string.Equals(old, path, StringComparison.Ordinal))
        {
            Delete(old);
        }

        // a sized rendition is the requested width, or the original when that is smaller
        var scale = best.Width > width ? (double)width / best.Width : 1;
        row.SourcePath = best.FilePath;
        row.Path = path;
        row.Width = (int)Math.Round(best.Width * scale);
        row.Height = (int)Math.Round(best.Height * scale);
        row.DownloadedAt = File.GetLastWriteTimeUtc(path);
        row.Tag = LanguageImageGate.TagPrefix + language + "_" + Hash($"{itemId:N}|{(int)type}|{best.FilePath}|{row.DownloadedAt.Value.Ticks}");
        row.BlurHash = BlurHash(path, row.Width, row.Height);
        return row;
    }

    private string? BlurHash(string path, int width, int height)
    {
        try
        {
            return _images.GetImageBlurHash(path, new ImageDimensions(width, height)) is { Length: > 0 } hash ? hash : null;
        }
        catch (Exception)
        {
            // no image encoder (or an image it cannot read): no blurhash, the client shows nothing while loading
            return null;
        }
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    private static void Delete(string? path)
    {
        if (path is not null && File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
