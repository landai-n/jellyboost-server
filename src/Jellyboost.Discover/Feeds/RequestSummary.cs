using Jellyboost.Discover.Arr;
using Jellyboost.Discover.Storage;

namespace Jellyboost.Discover.Feeds;

/// <summary>
/// Where a wanted title stands when nothing is downloading: not out yet, being searched, or not
/// found. Searching means Radarr/Sonarr run a search for it right now, or one was asked for moments
/// ago (the command may not be queued yet, and a grab takes a moment to reach the queue). Otherwise
/// nothing in the queue means no release matched (they keep watching their indexers for new ones).
/// </summary>
public static class RequestSummary
{
    /// <summary>After a request or a search, how long it counts as searching without a running search command.</summary>
    public static readonly TimeSpan SearchGrace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// null when there is nothing to show: not wanted, already there, or downloading.
    /// `request` is Discover's record of who asked, when (null for titles added in Radarr/Sonarr directly).
    /// </summary>
    public static JellyboostDiscoverRequestInfo? From(ArrMedia media, RequestRecord? request, DateTime now)
    {
        if (media.Queue.Count > 0)
        {
            return null;
        }

        List<int> seasons;
        bool unreleased;
        if (media.MediaType == "movie")
        {
            if (!media.Monitored || media.HasFile)
            {
                return null;
            }

            seasons = new();
            unreleased = !media.IsAvailable;
        }
        else
        {
            var wanted = media.Wanted;
            if (wanted.Count == 0)
            {
                return null;
            }

            seasons = wanted.Select(s => s.SeasonNumber).ToList();
            // no monitored episode has aired yet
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
