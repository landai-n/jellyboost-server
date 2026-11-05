using Jellyboost.Discover.Grab;
using Jellyboost.Discover.Storage;

namespace Jellyboost.Discover.Feeds;

/// <summary>
/// Where a wanted title stands when nothing is downloading: not out yet, being searched, or not
/// found. Searching means jellyboost-grab is searching for it or has a search due, or one was asked for moments
/// ago (a grab takes a moment to reach the queue). Otherwise nothing downloading means no release matched yet
/// (it searches again on its own schedule).
/// </summary>
public static class RequestSummary
{
    /// <summary>After a request or a search, how long it counts as searching without a running search command.</summary>
    public static readonly TimeSpan SearchGrace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// null when there is nothing to show: not wanted, already there, or downloading.
    /// `request` is Discover's record of who asked, when (null for titles jellyboost-grab took from the library or was asked for elsewhere).
    /// </summary>
    public static JellyboostDiscoverRequestInfo? From(GrabMedia media, RequestRecord? request, DateTime now)
    {
        if (media.Queue.Count > 0)
        {
            return null;
        }

        List<int> seasons;
        bool unreleased;
        if (media.MediaType == "movie")
        {
            if (!media.Wanted || media.HasFile)
            {
                return null;
            }

            seasons = new();
            unreleased = !media.IsAvailable;
        }
        else
        {
            var wanted = media.WantedSeasons;
            if (wanted.Count == 0)
            {
                return null;
            }

            seasons = wanted.Select(s => s.Season).ToList();
            // no wanted episode has aired yet
            unreleased = wanted.All(s => s.Aired == 0);
        }

        // a request or a new search counts as searching for a moment, even on a title added long ago
        var since = new[] { media.Added, request?.At, request?.SearchedAt }.Max() ?? DateTime.MinValue;
        var state = unreleased ? RequestState.Unreleased
            : media.Searching || now - since < SearchGrace ? RequestState.Searching
            : RequestState.NotFound;
        return new JellyboostDiscoverRequestInfo
        {
            State = state,
            RequestedAt = request?.At ?? media.Added,
            RequestedBy = request?.UserName,
            Seasons = seasons,
        };
    }
}
