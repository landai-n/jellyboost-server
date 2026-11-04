using Jellyboost.Abstractions;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Querying;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>A movie or a season: the unit the archive policy and the automatic pruning decide about.</summary>
public sealed class ArchiveUnit
{
    /// <summary>Initializes a new instance of the <see cref="ArchiveUnit"/> class.</summary>
    /// <param name="kind"><c>movie</c> or <c>season</c>.</param>
    /// <param name="id">The movie or the season.</param>
    /// <param name="seriesId">The series of a season.</param>
    /// <param name="title">Display title.</param>
    /// <param name="items">The movie, or the episodes of the season.</param>
    public ArchiveUnit(string kind, Guid id, Guid? seriesId, string title, List<BaseItem> items)
    {
        Kind = kind;
        Id = id;
        SeriesId = seriesId;
        Title = title;
        Items = items;
    }

    /// <summary>Gets <c>movie</c> or <c>season</c>.</summary>
    public string Kind { get; }

    /// <summary>Gets the movie or season id.</summary>
    public Guid Id { get; }

    /// <summary>Gets the series of a season.</summary>
    public Guid? SeriesId { get; }

    /// <summary>Gets the display title.</summary>
    public string Title { get; }

    /// <summary>Gets the movie, or the episodes of the season.</summary>
    public List<BaseItem> Items { get; }

    /// <summary>Gets or sets when it was added (a season: its newest episode), UTC.</summary>
    public DateTime AddedAt { get; set; }

    /// <summary>Gets or sets the latest real play by anyone, UTC.</summary>
    public DateTime? LastPlayedAt { get; set; }

    /// <summary>Gets or sets the latest read from the archive or restore of one of its files, UTC.</summary>
    public DateTime? LastAccessAt { get; set; }

    /// <summary>Groups movies and episodes into movies and seasons (episodes without a season are left out).</summary>
    /// <param name="items">Movies and episodes.</param>
    /// <returns>The units.</returns>
    public static List<ArchiveUnit> Group(IReadOnlyList<BaseItem> items)
    {
        var units = new List<ArchiveUnit>();
        foreach (var movie in items.OfType<MediaBrowser.Controller.Entities.Movies.Movie>())
        {
            units.Add(new ArchiveUnit("movie", movie.Id, null, movie.Name, [movie]));
        }

        foreach (var season in items.OfType<Episode>().Where(e => e.SeasonId != Guid.Empty).GroupBy(e => e.SeasonId))
        {
            var first = season.First();
            var items2 = season.Cast<BaseItem>().ToList();
            units.Add(new ArchiveUnit("season", season.Key, first.SeriesId == Guid.Empty ? null : first.SeriesId, $"{first.SeriesName} S{first.ParentIndexNumber ?? 0:00}", items2));
        }

        return units;
    }
}

/// <summary>Loads everything that says somebody is, or may be, interested in an item. Shared by the archive policy and the automatic pruning.</summary>
public sealed class ArchiveWatchLoader
{
    // Jellyfin keeps unmatched user data under this id
    private static readonly Guid PlaceholderId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly IUserManager _users;
    private readonly ITVSeriesManager _tvSeries;
    private readonly IDbContextFactory<JellyfinDbContext> _jellyfinDb;
    private readonly PlayedMarkService _marks;
    private readonly IEnumerable<IArchiveWatchlistSource> _watchlists;
    private readonly ILogger<ArchiveWatchLoader> _logger;

    /// <summary>Initializes a new instance of the <see cref="ArchiveWatchLoader"/> class.</summary>
    /// <param name="users">The user manager.</param>
    /// <param name="tvSeries">The TV series manager (Next Up).</param>
    /// <param name="jellyfinDb">The server database (user data in bulk).</param>
    /// <param name="marks">The manual played marks.</param>
    /// <param name="watchlists">The optional watchlist sources (Discover requests).</param>
    /// <param name="logger">The logger.</param>
    public ArchiveWatchLoader(
        IUserManager users,
        ITVSeriesManager tvSeries,
        IDbContextFactory<JellyfinDbContext> jellyfinDb,
        PlayedMarkService marks,
        IEnumerable<IArchiveWatchlistSource> watchlists,
        ILogger<ArchiveWatchLoader> logger)
    {
        _users = users;
        _tvSeries = tvSeries;
        _jellyfinDb = jellyfinDb;
        _marks = marks;
        _watchlists = watchlists;
        _logger = logger;
    }

    /// <summary>Reads everybody's plays, favourites, resume positions, Next Up and watchlists.</summary>
    /// <param name="staleBefore">Watching that stopped before this is abandoned: it no longer protects (in progress, Next Up).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>What is known.</returns>
    public async Task<ArchiveWatch> LoadAsync(DateTime staleBefore, CancellationToken ct)
    {
        var users = _users.GetUsers().ToList();
        var userIds = users.Select(u => u.Id).ToHashSet();
        var active = users.Where(u => !u.HasPermission(PermissionKind.IsDisabled)).ToList();
        var activeIds = active.Select(u => u.Id).ToHashSet();

        // one query for everybody's plays, favorites and resume positions
        List<UserRow> rows;
        var db = await _jellyfinDb.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            rows = (await db.UserData.AsNoTracking()
                .Where(d => d.ItemId != PlaceholderId && (d.LastPlayedDate != null || d.IsFavorite || d.PlaybackPositionTicks > 0))
                .Select(d => new { d.ItemId, d.UserId, d.LastPlayedDate, d.IsFavorite, d.Played, d.PlaybackPositionTicks })
                .ToListAsync(ct).ConfigureAwait(false))
                .Where(d => userIds.Contains(d.UserId))
                .Select(d => new UserRow(d.ItemId, d.UserId, d.LastPlayedDate, d.IsFavorite, d.Played, d.PlaybackPositionTicks))
                .ToList();
        }

        // a manual "mark as played" stamps the date with now: count the play before it instead
        var marks = await _marks.LoadAsync(ct).ConfigureAwait(false);
        var watch = new ArchiveWatch();
        foreach (var row in rows)
        {
            marks.TryGetValue((row.UserId, row.ItemId), out var mark);
            watch.AddPlay(row.ItemId, PlayedMarkService.Resolve(row.LastPlayedDate, mark));
            if (row.IsFavorite)
            {
                watch.AddFavorite(row.ItemId);
            }

            if (row.PlaybackPositionTicks > 0 && !row.Played && activeIds.Contains(row.UserId) && row.LastPlayedDate >= staleBefore)
            {
                watch.AddInProgress(row.ItemId);
            }
        }

        // Next Up: the episode each active user would watch next, in every series they watched lately
        foreach (var user in active)
        {
            ct.ThrowIfCancellationRequested();
            var nextUp = _tvSeries.GetNextUp(
                new NextUpQuery { User = user, EnableResumable = true, EnableTotalRecordCount = false, NextUpDateCutoff = staleBefore },
                new DtoOptions(false));
            foreach (var episode in nextUp.Items.OfType<Episode>())
            {
                watch.AddNextUp(episode.SeasonId);
            }
        }

        foreach (var source in _watchlists)
        {
            try
            {
                foreach (var entry in source.GetWatchlist())
                {
                    watch.AddListed(entry);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Watchlist source {Source} failed; the pass is abandoned rather than run without it", source.GetType().Name);
                throw;
            }
        }

        return watch;
    }

    private sealed record UserRow(Guid ItemId, Guid UserId, DateTime? LastPlayedDate, bool IsFavorite, bool Played, long PlaybackPositionTicks);

}

    /// <summary>Everything that says somebody is, or may be, interested in an item.</summary>
    public sealed class ArchiveWatch
    {
        private readonly Dictionary<Guid, DateTime> _played = new();
        private readonly HashSet<Guid> _favorites = new();
        private readonly HashSet<Guid> _inProgress = new();
        private readonly HashSet<Guid> _nextUpSeasons = new();
        private readonly Dictionary<Guid, ArchiveWatchlistEntry> _listed = new();

        public void AddPlay(Guid itemId, DateTime? at)
        {
            if (at is { } t && (!_played.TryGetValue(itemId, out var old) || t > old))
            {
                _played[itemId] = DateTime.SpecifyKind(t, DateTimeKind.Utc);
            }
        }

        public void AddFavorite(Guid itemId) => _favorites.Add(itemId);

        public void AddInProgress(Guid itemId) => _inProgress.Add(itemId);

        public void AddNextUp(Guid seasonId) => _nextUpSeasons.Add(seasonId);

        public void AddListed(ArchiveWatchlistEntry entry) => _listed.TryAdd(entry.ItemId, entry);

        public DateTime? LastPlayed(ArchiveUnit unit)
        {
            DateTime? latest = null;
            foreach (var item in unit.Items)
            {
                if (_played.TryGetValue(item.Id, out var t) && (latest is null || t > latest))
                {
                    latest = t;
                }
            }

            return latest;
        }

        public (string Reason, string? Detail)? Protection(ArchiveUnit unit)
        {
            if (unit.Kind == "movie")
            {
                var id = unit.Items[0].Id;
                if (_favorites.Contains(id))
                {
                    return ("favorite", null);
                }

                if (_inProgress.Contains(id))
                {
                    return ("in-progress", null);
                }

                return _listed.TryGetValue(id, out var m) ? (m.Reason, m.Detail) : null;
            }

            // a season: its own favorite, its series' favorite, a favorite episode; nobody mid-episode or next in line in it
            if (unit.SeriesId is { } series && _favorites.Contains(series))
            {
                return ("favorite-series", null);
            }

            if (_favorites.Contains(unit.Id))
            {
                return ("favorite-season", null);
            }

            if (unit.Items.Any(i => _favorites.Contains(i.Id)))
            {
                return ("favorite", null);
            }

            if (unit.Items.Any(i => _inProgress.Contains(i.Id)))
            {
                return ("in-progress", null);
            }

            if (_nextUpSeasons.Contains(unit.Id))
            {
                return ("next-up", null);
            }

            if (_listed.TryGetValue(unit.Id, out var s) || (unit.SeriesId is { } sid && _listed.TryGetValue(sid, out s)))
            {
                return (s.Reason, s.Detail);
            }

            return null;
        }
    }
