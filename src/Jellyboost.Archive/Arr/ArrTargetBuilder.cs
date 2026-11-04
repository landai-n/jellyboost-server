using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyboost.Archive.Arr;

/// <summary>Builds what the arr client is asked about from library items. Paths are always STS (library) paths.</summary>
public static class ArrTargetBuilder
{
    /// <summary>Builds the target of a file: its episodes (or movie) with the provider ids the arr is searched by.</summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="itemIds">The library items of the file (several for a multi-episode file).</param>
    /// <param name="stsPath">The library path of the file.</param>
    /// <returns>The target, or null when the item is neither an episode nor a video.</returns>
    public static ArrTarget? Build(ILibraryManager libraryManager, IEnumerable<Guid> itemIds, string stsPath)
    {
        var ids = itemIds.ToList();
        var item = ids.Select(id => libraryManager.GetItemById(id)).FirstOrDefault(i => i is not null);
        if (item is Episode episode)
        {
            var series = libraryManager.GetItemById(episode.SeriesId);
            int? tvdb = int.TryParse(series?.GetProviderId(MetadataProvider.Tvdb), out var t) ? t : null;
            var refs = new List<ArrEpisodeRef>();
            foreach (var id in ids)
            {
                if (libraryManager.GetItemById(id) is Episode e && e.IndexNumber is { } first)
                {
                    for (var i = first; i <= (e.IndexNumberEnd ?? first); i++)
                    {
                        refs.Add(new ArrEpisodeRef(e.ParentIndexNumber ?? 0, i));
                    }
                }
            }

            return ArrTarget.EpisodeFiles([stsPath], tvdb, refs);
        }

        if (item is Video video)
        {
            int? tmdb = int.TryParse(video.GetProviderId(MetadataProvider.Tmdb), out var m) ? m : null;
            return ArrTarget.Movie(stsPath, tmdb, video.GetProviderId(MetadataProvider.Imdb));
        }

        return null;
    }
}
