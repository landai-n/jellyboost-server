using Jellyboost.Grab;

namespace Jellyboost.Discover.Grab;

/// <summary>An active download of a title, with the episodes it brings by number.</summary>
public class GrabQueueItem
{
    public GrabDownload Download { get; set; } = new();

    /// <summary>Series only: the (season, episode) numbers of <see cref="GrabDownload.EpisodeIds"/>, when the title's episodes are known.</summary>
    public List<(int Season, int Episode)> Episodes { get; set; } = new();
}

/// <summary>A title in jellyboost-grab, keyed like everything else ("movie:123").</summary>
public class GrabMedia
{
    public string MediaType { get; set; } = "movie";
    public int TmdbId { get; set; }
    /// <summary>The title id in jellyboost-grab.</summary>
    public int GrabId { get; set; }
    /// <summary>Wanted: a movie to fetch; a series that follows its new episodes.</summary>
    public bool Wanted { get; set; }
    /// <summary>Movies: there is a file. Series: at least one episode has a file.</summary>
    public bool HasFile { get; set; }
    /// <summary>Movies: out. Series: an episode has aired.</summary>
    public bool IsAvailable { get; set; } = true;
    /// <summary>When it was added: jellyboost-grab does not say, so only Discover's own record of a request dates one.</summary>
    public DateTime? Added { get; set; }
    /// <summary>Series: the episode counts.</summary>
    public GrabEpisodeCounts Episodes { get; set; } = new();
    /// <summary>Series, regular seasons only (no specials); filled for the series that are being fetched or wanted.</summary>
    public List<GrabSeason> Seasons { get; set; } = new();
    public List<GrabQueueItem> Queue { get; set; } = new();
    /// <summary>jellyboost-grab is searching for this title, or a search is due.</summary>
    public bool Searching { get; set; }

    /// <summary>A copy that carries these seasons.</summary>
    public GrabMedia WithSeasons(List<GrabSeason> seasons)
    {
        var copy = (GrabMedia)MemberwiseClone();
        copy.Seasons = seasons;
        return copy;
    }

    /// <summary>Series: every episode there, or every aired one of a title that follows its episodes.</summary>
    public bool Complete => Episodes.OnDisk > 0 && (Episodes.OnDisk >= Episodes.Total || (Wanted && Episodes.Aired > 0 && Episodes.OnDisk >= Episodes.Aired));

    /// <summary>Seasons (or the movie) jellyboost-grab is told to fetch and does not have yet.</summary>
    public List<GrabSeason> WantedSeasons => Seasons.Where(s => s.Wanted && !s.Complete).ToList();
}
