using System.Collections.Concurrent;
using Jellyboost.Abstractions;
using Jellyboost.Discover.Tmdb;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Discover.Feeds;

/// <summary>
/// Gives each Discover card the poster the library shows (or will show) the person looking at it, instead of TMDB's default
/// poster for the language asked:
/// <list type="bullet">
/// <item>a title in the library: the tag of its Primary image, as the DTO service gives it to that person (so the poster in their
/// language when Jellyboost.Languages has one, a local poster, a poster chosen by hand...);</item>
/// <item>any other title: the poster <see cref="PosterChoice.Predict{T}"/> says Jellyfin will save, then show them, once it is added.</item>
/// </list>
/// TMDB's posters of a title are kept 7 days (one call per title, for every person and language). Never throws but on
/// cancellation: a title whose posters cannot be had keeps TMDB's default.
/// </summary>
public class PosterResolver
{
    private static readonly TimeSpan PostersTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(10);
    private const int Parallelism = 8;

    private static readonly DtoOptions PrimaryOnly = new(false)
    {
        ImageTypes = [ImageType.Primary],
        ImageTypeLimit = 1,
        EnableUserData = false,
        AddCurrentProgram = false,
    };

    private readonly TmdbClient _tmdb;
    private readonly ILibraryManager _library;
    private readonly IDtoService _dto;
    private readonly IUserManager _users;
    private readonly IServerConfigurationManager _server;
    private readonly IUserMetadataLanguage _userLanguages;
    private readonly ILogger<PosterResolver> _logger;
    private readonly ConcurrentDictionary<string, (DateTime At, TimeSpan Ttl, Task<IReadOnlyList<TmdbImageInfo>?> Posters)> _posters = new();

    public PosterResolver(TmdbClient tmdb, ILibraryManager library, IDtoService dto, IUserManager users, IServerConfigurationManager server, IUserMetadataLanguage userLanguages, ILogger<PosterResolver> logger)
    {
        _tmdb = tmdb;
        _library = library;
        _dto = dto;
        _users = users;
        _server = server;
        _userLanguages = userLanguages;
        _logger = logger;
    }

    public void Clear() => _posters.Clear();

    /// <summary>Sets <see cref="JellyboostDiscoverItem.PosterImageTag"/> or <see cref="JellyboostDiscoverItem.PosterPath"/> of overlaid items (changed in place).</summary>
    /// <param name="items">Items from <see cref="StatusOverlay.Apply"/> (copies, so they can be changed).</param>
    /// <param name="jellyfinUserId">The person looking, or null.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The same list.</returns>
    public async Task<List<JellyboostDiscoverItem>> ApplyAsync(List<JellyboostDiscoverItem> items, string? jellyfinUserId, CancellationToken ct)
    {
        var userId = jellyfinUserId is not null && Guid.TryParse(jellyfinUserId, out var id) && id != Guid.Empty ? id : (Guid?)null;
        var user = userId is { } u ? _users.GetUserById(u) : null;
        var readerLanguage = userId is { } r ? _userLanguages.GetMetadataLanguage(r) : null;

        var predict = new List<JellyboostDiscoverItem>();
        foreach (var item in items)
        {
            item.PosterImageTag = item.JellyfinId is { } jf ? LibraryTag(jf, user) : null;
            if (item.PosterImageTag is null)
            {
                predict.Add(item);
            }
        }

        if (predict.Count == 0)
        {
            return items;
        }

        var languages = new Dictionary<string, string?>
        {
            ["movie"] = LibraryLanguage(CollectionTypeOptions.movies),
            ["tv"] = LibraryLanguage(CollectionTypeOptions.tvshows),
        };
        await Parallel.ForEachAsync(predict, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct }, async (item, token) =>
        {
            var posters = await PostersAsync(item.MediaType, item.TmdbId, token).ConfigureAwait(false);
            if (posters is { Count: > 0 } && PosterChoice.Predict(posters, languages.GetValueOrDefault(item.MediaType), readerLanguage) is { } best)
            {
                item.PosterPath = best.FilePath;
            }
        }).ConfigureAwait(false);
        return items;
    }

    /// <summary>
    /// The metadata language of the library a new title of that kind goes to: the first library of that type that sets one, else
    /// the server's (what <c>BaseItem.GetPreferredMetadataLanguage</c> finds for an item there).
    /// </summary>
    internal string? LibraryLanguage(CollectionTypeOptions type)
        => _library.GetVirtualFolders()
               .Where(f => f.CollectionType == type)
               .Select(f => f.LibraryOptions?.PreferredMetadataLanguage)
               .FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))
           ?? _server.Configuration.PreferredMetadataLanguage;

    private string? LibraryTag(string jellyfinId, Jellyfin.Database.Implementations.Entities.User? user)
    {
        try
        {
            if (!Guid.TryParse(jellyfinId, out var itemId) || _library.GetItemById(itemId) is not { } item || !item.HasImage(ImageType.Primary, 0))
            {
                return null;
            }

            var dto = _dto.GetBaseItemDto(item, PrimaryOnly, user);
            return dto.ImageTags?.GetValueOrDefault(ImageType.Primary);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "No library poster for {Item}", jellyfinId);
            return null;
        }
    }

    private async Task<IReadOnlyList<TmdbImageInfo>?> PostersAsync(string mediaType, int tmdbId, CancellationToken ct)
    {
        var key = mediaType + ":" + tmdbId;
        var now = DateTime.UtcNow;
        var entry = _posters.AddOrUpdate(
            key,
            _ => (now, PostersTtl, FetchAsync(mediaType, tmdbId)),
            (_, old) => now - old.At < old.Ttl ? old : (now, PostersTtl, FetchAsync(mediaType, tmdbId)));
        var posters = await entry.Posters.WaitAsync(ct).ConfigureAwait(false);
        if (posters is null)
        {
            // try again soon rather than in a week
            _posters.TryUpdate(key, (entry.At, FailureTtl, entry.Posters), entry);
        }

        return posters;
    }

    private async Task<IReadOnlyList<TmdbImageInfo>?> FetchAsync(string mediaType, int tmdbId)
    {
        try
        {
            var images = await _tmdb.ImagesAsync(mediaType, tmdbId, CancellationToken.None).ConfigureAwait(false);
            return images?.Posters.Where(p => !string.IsNullOrEmpty(p.FilePath)).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not get the posters of {Type} {Id}", mediaType, tmdbId);
            return null;
        }
    }
}
