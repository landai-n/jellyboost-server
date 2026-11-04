using System.Collections.Concurrent;
using Jellyboost.Abstractions;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using MediaBrowser.Controller;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyboost.Languages.Images;

/// <summary>
/// The rows of <c>ItemLanguageImages</c>, kept in memory (every item list reads them for its image tags), and their files under
/// <c>{metadata}/jellyboost-languages/</c>. Answers the image endpoint through <see cref="LanguageImageGate"/>. Only items whose
/// library language differs from a wanted language have rows: a few per title and language.
/// </summary>
public sealed class LanguageImageIndex : ILanguageImageSource
{
    private readonly JellyboostDatabase _database;
    private readonly IServerApplicationPaths _paths;
    private readonly Lock _lock = new();
    private ConcurrentDictionary<(Guid ItemId, string Language, int Type), ItemLanguageImage>? _rows;

    /// <summary>Initializes a new instance of the <see cref="LanguageImageIndex"/> class.</summary>
    /// <param name="database">The Jellyboost database.</param>
    /// <param name="paths">The server paths (internal metadata folder).</param>
    public LanguageImageIndex(JellyboostDatabase database, IServerApplicationPaths paths)
    {
        _database = database;
        _paths = paths;
    }

    /// <summary>Gets the folder of the per-language images of an item.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The folder (not created).</returns>
    public string FolderOf(Guid itemId)
    {
        var id = itemId.ToString("N");
        return Path.Combine(_paths.InternalMetadataPath, "jellyboost-languages", id[..2], id);
    }

    /// <summary>Gets the row of an item, language and image type.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="language">The wanted language.</param>
    /// <param name="type">The image type.</param>
    /// <returns>The row (its path is null when TMDB had none), or null when never fetched.</returns>
    public ItemLanguageImage? Get(Guid itemId, string language, ImageType type)
        => Load().TryGetValue((itemId, language, (int)type), out var row) ? row : null;

    /// <summary>Gets the downloaded image of an item in a language, if any.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="language">The wanted language.</param>
    /// <param name="type">The image type.</param>
    /// <returns>The row with a file and a tag, or null for the library image.</returns>
    public ItemLanguageImage? GetImage(Guid itemId, string language, ImageType type)
        => Get(itemId, language, type) is { Path: not null, Tag: not null } row ? row : null;

    /// <inheritdoc />
    public LanguageImageFile? Find(Guid itemId, ImageType type, string tag)
    {
        // jbl{language}_{hash}
        var end = tag.IndexOf('_', StringComparison.Ordinal);
        if (end <= LanguageImageGate.TagPrefix.Length)
        {
            return null;
        }

        var language = tag[LanguageImageGate.TagPrefix.Length..end];
        return GetImage(itemId, language, type) is { } row && string.Equals(row.Tag, tag, StringComparison.Ordinal) && File.Exists(row.Path)
            ? new LanguageImageFile(row.Path!, row.DownloadedAt ?? row.FetchedAt, row.Width, row.Height)
            : null;
    }

    /// <summary>Saves rows (inserted or replaced) in the database and in memory.</summary>
    /// <param name="rows">The rows.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task SaveAsync(IReadOnlyCollection<ItemLanguageImage> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            var ids = rows.Select(r => r.ItemId).Distinct().ToArray();
            var existing = await context.ItemLanguageImages
                .Where(i => ids.Contains(i.ItemId))
                .ToDictionaryAsync(i => (i.ItemId, i.Language, i.ImageType), ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                if (existing.TryGetValue((row.ItemId, row.Language, row.ImageType), out var current))
                {
                    context.Entry(current).CurrentValues.SetValues(row);
                }
                else
                {
                    context.ItemLanguageImages.Add(row);
                }
            }

            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var loaded = Load();
        foreach (var row in rows)
        {
            loaded[(row.ItemId, row.Language, row.ImageType)] = row;
        }
    }

    /// <summary>Forgets the images of an item and deletes their files (the item was removed from the library).</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task RemoveAsync(Guid itemId, CancellationToken ct)
    {
        var context = _database.CreateContext();
        await using (context.ConfigureAwait(false))
        {
            await context.ItemLanguageImages.Where(i => i.ItemId == itemId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        var loaded = Load();
        foreach (var key in loaded.Keys.Where(k => k.ItemId == itemId).ToArray())
        {
            loaded.TryRemove(key, out _);
        }

        var folder = FolderOf(itemId);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, true);
        }
    }

    private ConcurrentDictionary<(Guid ItemId, string Language, int Type), ItemLanguageImage> Load()
    {
        if (_rows is { } rows)
        {
            return rows;
        }

        lock (_lock)
        {
            if (_rows is null)
            {
                using var context = _database.CreateContext();
                _rows = new(context.ItemLanguageImages.AsNoTracking().ToList().ToDictionary(i => (i.ItemId, i.Language, i.ImageType)));
            }

            return _rows;
        }
    }
}
