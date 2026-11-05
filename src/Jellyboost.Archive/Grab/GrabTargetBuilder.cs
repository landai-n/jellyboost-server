using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyboost.Archive.Grab;

/// <summary>Builds what jellyboost-grab is asked about from library items. Paths are always STS (library) paths.</summary>
public static class GrabTargetBuilder
{
    /// <summary>Builds the target of a file: its episodes (or movie) with the TMDB id jellyboost-grab is searched by.</summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="itemIds">The library items of the file (several for a multi-episode file).</param>
    /// <param name="stsPath">The library path of the file.</param>
    /// <returns>The target, or null when the item is neither an episode nor a video.</returns>
    public static GrabTarget? Build(ILibraryManager libraryManager, IEnumerable<Guid> itemIds, string stsPath)
    {
        var ids = itemIds.ToList();
        var item = ids.Select(id => libraryManager.GetItemById(id)).FirstOrDefault(i => i is not null);
        if (item is Episode episode)
        {
            var series = libraryManager.GetItemById(episode.SeriesId);
            int? tmdb = int.TryParse(series?.GetProviderId(MetadataProvider.Tmdb), out var t) ? t : null;
            var refs = new List<GrabEpisodeRef>();
            foreach (var id in ids)
            {
                if (libraryManager.GetItemById(id) is Episode e && e.IndexNumber is { } first)
                {
                    for (var i = first; i <= (e.IndexNumberEnd ?? first); i++)
                    {
                        refs.Add(new GrabEpisodeRef(e.ParentIndexNumber ?? 0, i));
                    }
                }
            }

            return GrabTarget.EpisodeFiles([stsPath], tmdb, refs);
        }

        if (item is Video video)
        {
            int? tmdb = int.TryParse(video.GetProviderId(MetadataProvider.Tmdb), out var m) ? m : null;
            return GrabTarget.Movie(stsPath, tmdb);
        }

        return null;
    }
}
