using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyboost.Discover.Feeds;

/// <summary>"movie:123" / "tv:456" (TMDB ids) -> Jellyfin item id, for titles already in the library.</summary>
public class LibraryIndex
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private readonly ILibraryManager _libraryManager;
    private (DateTime At, Dictionary<string, string> Map)? _cache;

    public LibraryIndex(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    public IReadOnlyDictionary<string, string> Get()
    {
        var cache = _cache;
        if (cache is not null && DateTime.UtcNow - cache.Value.At < Ttl)
        {
            return cache.Value.Map;
        }

        var map = new Dictionary<string, string>();
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series },
            Recursive = true,
            IsVirtualItem = false,
        });
        foreach (var item in items)
        {
            var tmdb = item.GetProviderId(MetadataProvider.Tmdb);
            if (string.IsNullOrEmpty(tmdb))
            {
                continue;
            }

            var type = item.GetBaseItemKind() == BaseItemKind.Movie ? "movie" : "tv";
            map[type + ":" + tmdb] = item.Id.ToString("N");
        }

        _cache = (DateTime.UtcNow, map);
        return map;
    }

    public void Invalidate() => _cache = null;

    /// <summary>Episodes Jellyfin has per season of a series (season number -> count).</summary>
    public Dictionary<int, int> SeasonEpisodes(string jellyfinSeriesId)
    {
        if (!Guid.TryParse(jellyfinSeriesId, out var id))
        {
            return new();
        }

        return _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                AncestorIds = new[] { id },
                Recursive = true,
                IsVirtualItem = false,
            })
            .Where(e => e.ParentIndexNumber is > 0)
            .GroupBy(e => e.ParentIndexNumber!.Value)
            .ToDictionary(g => g.Key, g => g.Count());
    }
}
