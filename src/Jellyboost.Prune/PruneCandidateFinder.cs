using System.Globalization;
using Jellyboost.Archive;
using Jellyboost.Archive.Configuration;
using Jellyboost.Data.Entities;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;

namespace Jellyboost.Prune;

/// <summary>A movie or a season the pruning looked at.</summary>
/// <param name="Kind"><c>movie</c> or <c>season</c>.</param>
/// <param name="ItemId">The movie or the season.</param>
/// <param name="SeriesId">The series of a season.</param>
/// <param name="Title">Display title.</param>
/// <param name="Bytes">The size of its files (from the inventory and the library, never from the disk).</param>
/// <param name="AddedAt">When it was added (a season: its newest episode), UTC.</param>
/// <param name="LastPlayedAt">The latest real play by anyone (manual "mark as played" dates ignored), UTC.</param>
/// <param name="Tier"><c>sts</c>, <c>lts</c> or <c>mixed</c>.</param>
/// <param name="Reason">Null for a candidate; otherwise why it is left alone (<c>favorite</c>, <c>in-progress</c>, <c>request</c>, <c>kept</c>, <c>kept-forever</c>, <c>too-new</c>, <c>moving</c>...).</param>
/// <param name="Detail">More on the reason (a user name, a number of days).</param>
public sealed record PruneUnit(
    string Kind,
    Guid ItemId,
    Guid? SeriesId,
    string Title,
    long Bytes,
    DateTime AddedAt,
    DateTime? LastPlayedAt,
    string Tier,
    string? Reason,
    string? Detail);

/// <summary>What one look at the library found.</summary>
/// <param name="At">When (UTC).</param>
/// <param name="Candidates">What may be announced, the first to go first.</param>
/// <param name="Excluded">Everything else, with why.</param>
public sealed record PruneEvaluation(DateTime At, IReadOnlyList<PruneUnit> Candidates, IReadOnlyList<PruneUnit> Excluded)
{
    /// <summary>Finds a unit, whether it is a candidate or excluded.</summary>
    /// <param name="itemId">The movie or season id.</param>
    /// <returns>The unit, or null when it is not in the library any more.</returns>
    public PruneUnit? Find(Guid itemId) => Candidates.FirstOrDefault(c => c.ItemId == itemId) ?? Excluded.FirstOrDefault(c => c.ItemId == itemId);
}

/// <summary>
/// Works out which movies and seasons may leave: nobody's favourite, nobody is watching or waiting for them, not kept, not new.
/// Shares the watch rules with the archive policy (<see cref="ArchiveWatchLoader"/>). Reads the library database, the user data
/// and the inventory only; it never touches a disk.
/// </summary>
public sealed class PruneCandidateFinder
{
    /// <summary>How long a "keep" protects a title when nobody plays it again.</summary>
    public static readonly TimeSpan KeepLasts = TimeSpan.FromDays(183);

    private readonly ILibraryManager _libraryManager;
    private readonly IServerConfigurationManager _config;
    private readonly ArchiveInventory _inventory;
    private readonly ArchiveJobStore _jobs;
    private readonly ArchiveRequestPlanner _planner;
    private readonly ArchiveWatchLoader _watchLoader;
    private readonly PruneNoticeStore _notices;
    private readonly PruneKeepForeverStore _keepForever;

    /// <summary>Initializes a new instance of the <see cref="PruneCandidateFinder"/> class.</summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="config">The server configuration (the archive policy's "unplayed" window decides what counts as watching).</param>
    /// <param name="inventory">The inventory.</param>
    /// <param name="jobs">The archive jobs.</param>
    /// <param name="planner">The planner (files of an item).</param>
    /// <param name="watchLoader">Everybody's plays, favourites, Next Up and watchlists.</param>
    /// <param name="notices">The notices (kept titles).</param>
    /// <param name="keepForever">The titles kept forever.</param>
    public PruneCandidateFinder(
        ILibraryManager libraryManager,
        IServerConfigurationManager config,
        ArchiveInventory inventory,
        ArchiveJobStore jobs,
        ArchiveRequestPlanner planner,
        ArchiveWatchLoader watchLoader,
        PruneNoticeStore notices,
        PruneKeepForeverStore keepForever)
    {
        _libraryManager = libraryManager;
        _config = config;
        _inventory = inventory;
        _jobs = jobs;
        _planner = planner;
        _watchLoader = watchLoader;
        _notices = notices;
        _keepForever = keepForever;
    }

    private static PruneKeepForever? ForeverOf(ArchiveUnit unit, Dictionary<Guid, PruneKeepForever> forever)
        => forever.GetValueOrDefault(unit.Id) ?? (unit.SeriesId is { } seriesId ? forever.GetValueOrDefault(seriesId) : null);

    /// <summary>Looks at the whole library.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="now">The current time (UTC).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The candidates in the order they would go, and the rest.</returns>
    public async Task<PruneEvaluation> EvaluateAsync(PruneSettings settings, DateTime now, CancellationToken cancellationToken)
    {
        var units = ArchiveUnit.Group(_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            IsVirtualItem = false,
            Recursive = true,
            DtoOptions = new DtoOptions(false),
        }));

        var window = ArchivePolicySettings.From(_config.GetConfiguration<JellyboostArchiveConfiguration>(JellyboostArchiveConfiguration.Key)).UnplayedDays;
        var watch = await _watchLoader.LoadAsync(now.AddDays(-window), cancellationToken).ConfigureAwait(false);
        var activeJobs = (await _jobs.ActiveAsync(cancellationToken).ConfigureAwait(false)).Select(j => j.FileId).ToHashSet();
        var kept = (await _notices.AllAsync(cancellationToken).ConfigureAwait(false))
            .Where(n => n.State == PruneNotice.Kept && n.ResolvedAt is { } at && at > now - KeepLasts)
            .GroupBy(n => n.ItemId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(n => n.ResolvedAt).First());

        var forever = (await _keepForever.ActiveAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(k => k.ItemId);

        var found = new List<PruneUnit>();
        foreach (var unit in units)
        {
            // a linked alternate version goes with its primary
            if (unit.Kind == "movie" && _planner.PrimaryOf((Video)unit.Items[0]).Id != unit.Id)
            {
                continue;
            }

            var files = unit.Kind == "movie"
                ? _planner.Expand(unit.Items[0])
                : unit.Items.Select(i => _planner.FileOf(i)).OfType<PlannedFile>().ToArray();
            if (files.Count == 0)
            {
                continue;
            }

            var rows = files.Select(f => _inventory.GetByFile(f.FileId)).ToList();
            var bytes = files.Select((f, i) => rows[i]?.Bytes is > 0 and var b ? b : _libraryManager.GetItemById(f.ItemId)?.Size ?? 0).Sum();
            var onLts = rows.Count(r => r is { ServedFromLts: true });
            var tier = onLts == 0 ? "sts" : onLts == files.Count ? "lts" : "mixed";
            var addedAt = unit.Items.Max(i => i.DateCreated);
            var lastPlayed = watch.LastPlayed(unit);

            string? reason = null;
            string? detail = null;
            if (ForeverOf(unit, forever) is { } always)
            {
                // kept forever (the movie, the season or its series): nothing else matters, and archiving is not affected
                reason = "kept-forever";
                detail = always.UserName;
            }
            else if (rows.Any(r => r is { Tier: StorageTier.Archiving or StorageTier.LtsDraining or StorageTier.Restoring or StorageTier.StsDraining }))
            {
                reason = "moving";
            }
            else if (files.Any(f => activeJobs.Contains(f.FileId)))
            {
                reason = "job-active";
            }
            else if (watch.Protection(unit) is { } protection)
            {
                (reason, detail) = protection;
            }
            else if (kept.TryGetValue(unit.Id, out var keep) && (lastPlayed is null || lastPlayed <= keep.ResolvedAt))
            {
                // kept lasts until somebody watches it again, or six months
                reason = "kept";
                detail = keep.ResolvedByName;
            }
            else if (addedAt > now.AddDays(-settings.MinAgeDays))
            {
                reason = "too-new";
                detail = ((int)(now - addedAt).TotalDays).ToString(CultureInfo.InvariantCulture);
            }

            found.Add(new PruneUnit(unit.Kind, unit.Id, unit.SeriesId, unit.Title, bytes, addedAt, lastPlayed, tier, reason, detail));
        }

        // oldest last real play first; a title nobody played is as old as the day it was added; ties by the day it was added
        var candidates = found.Where(u => u.Reason is null)
            .OrderBy(u => u.LastPlayedAt ?? u.AddedAt)
            .ThenBy(u => u.AddedAt)
            .ThenBy(u => u.Title, StringComparer.Ordinal)
            .ToList();
        return new PruneEvaluation(now, candidates, found.Where(u => u.Reason is not null).ToList());
    }
}
