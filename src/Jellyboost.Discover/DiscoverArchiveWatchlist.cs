using Jellyboost.Abstractions;
using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Storage;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyboost.Discover;

/// <summary>
/// Tells the archive policy which library titles a Discover request still waits for: requested by a user who has not watched
/// them (a movie not played, a series or the requested seasons with an unplayed episode). Answers from the database only.
/// </summary>
public class DiscoverArchiveWatchlist : IArchiveWatchlistSource
{
    private readonly StateStore _state;
    private readonly LibraryIndex _index;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _users;
    private readonly IUserDataManager _userData;

    public DiscoverArchiveWatchlist(StateStore state, LibraryIndex index, ILibraryManager libraryManager, IUserManager users, IUserDataManager userData)
    {
        _state = state;
        _index = index;
        _libraryManager = libraryManager;
        _users = users;
        _userData = userData;
    }

    /// <inheritdoc />
    public IReadOnlyList<ArchiveWatchlistEntry> GetWatchlist()
    {
        var entries = new List<ArchiveWatchlistEntry>();
        var library = _index.Get();
        foreach (var (key, request) in _state.LoadRequests())
        {
            if (!library.TryGetValue(key, out var itemId) || !Guid.TryParse(itemId, out var id)
                || !Guid.TryParse(request.UserId, out var userId) || _users.GetUserById(userId) is not { } user
                || _libraryManager.GetItemById(id) is not { } item)
            {
                continue;
            }

            if (item is Series series)
            {
                // the requested seasons (all when none are named) that the requester has not finished
                var unplayed = _libraryManager.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = [BaseItemKind.Episode],
                        AncestorIds = [series.Id],
                        Recursive = true,
                        IsVirtualItem = false,
                    })
                    .OfType<Episode>()
                    .Where(e => e.SeasonId != Guid.Empty && e.ParentIndexNumber is > 0 && (request.Seasons.Count == 0 || request.Seasons.Contains(e.ParentIndexNumber!.Value)))
                    .Where(e => _userData.GetUserData(user, e)?.Played != true)
                    .Select(e => e.SeasonId)
                    .Distinct();
                entries.AddRange(unplayed.Select(s => new ArchiveWatchlistEntry(s, "request", request.UserName)));
            }
            else if (_userData.GetUserData(user, item)?.Played != true)
            {
                entries.Add(new ArchiveWatchlistEntry(id, "request", request.UserName));
            }
        }

        return entries;
    }
}
