using Jellyboost.Archive.Arr;
using Jellyboost.Releases.Api;

namespace Jellyboost.Releases;

/// <summary>Outcome of <see cref="ReleasesService.SearchAsync"/>.</summary>
public enum ReleasesSearchOutcome
{
    /// <summary>Walks were started or were already running.</summary>
    Started,

    /// <summary>Every known file already has the best tier.</summary>
    AlreadyBest,

    /// <summary>The item has no media file.</summary>
    NoFiles,
}

/// <summary>
/// What arr-releases says about an item's quality tier, and the search for a better version. The item's files come from the
/// library and the archive inventory; only their STS paths are sent to arr-releases, so the archive disk is never involved.
/// </summary>
public sealed class ReleasesService
{
    /// <summary>The most files looked up for one item; a series beyond that is summarised from its first files.</summary>
    public const int MaxFiles = 2000;

    /// <summary>The most items listed in a response.</summary>
    public const int MaxItems = 200;

    private readonly IReleasesClient _client;
    private readonly IReleasesFileSource _files;
    private readonly IReleasesConnectionProvider _connection;
    private readonly ILocalTierSource? _local;
    private readonly IReleasesPreparation? _preparation;
    private readonly ArrPathMapper? _paths;

    /// <summary>Initializes a new instance of the <see cref="ReleasesService"/> class.</summary>
    /// <param name="client">The arr-releases client.</param>
    /// <param name="files">The file source.</param>
    /// <param name="connection">The connection provider (only asked whether arr-releases is configured).</param>
    /// <param name="local">Works out the tier of a file arr-releases does not report; without it such a file has no tier.</param>
    /// <param name="preparation">Restores the files of a title on the archive disk before its search starts; without it the search goes to arr-releases as it is.</param>
    /// <param name="paths">Jellyfin to arr path translation, to tell which files arr-releases reports.</param>
    public ReleasesService(
        IReleasesClient client,
        IReleasesFileSource files,
        IReleasesConnectionProvider connection,
        ILocalTierSource? local = null,
        IReleasesPreparation? preparation = null,
        ArrPathMapper? paths = null)
    {
        _client = client;
        _files = files;
        _connection = connection;
        _local = local;
        _preparation = preparation;
        _paths = paths;
    }

    /// <summary>Gets the tiers of an item.</summary>
    /// <param name="itemId">The library item.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The tiers, or null when the item does not exist or has no files of its own.</returns>
    /// <exception cref="ReleasesException">arr-releases is not configured or cannot be used.</exception>
    public async Task<JellyboostReleasesItem?> GetAsync(Guid itemId, CancellationToken ct)
    {
        EnsureConfigured();
        var files = _files.Resolve(itemId);
        if (files is null)
        {
            return null;
        }

        var (items, _) = await LookupAsync(files, ct).ConfigureAwait(false);
        return Build(itemId, files, items, _preparation?.Get(itemId));
    }

    /// <summary>
    /// Starts a walk for the files of an item. When some of them are on the archive disk they are brought back first and the walk
    /// starts by itself afterwards (see <see cref="IReleasesPreparation"/>); the caller sees the same answer either way.
    /// </summary>
    /// <param name="itemId">The library item.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="userId">The user who asked.</param>
    /// <returns>The outcome and the item as it is now; null when the item does not exist.</returns>
    /// <exception cref="ReleasesException">arr-releases is not configured, cannot be used or does not know the file.</exception>
    public async Task<(ReleasesSearchOutcome Outcome, JellyboostReleasesSearchResult? Result)?> SearchAsync(Guid itemId, CancellationToken ct, Guid? userId = null)
    {
        EnsureConfigured();
        var files = _files.Resolve(itemId);
        if (files is null)
        {
            return null;
        }

        if (files.Count == 0)
        {
            return (ReleasesSearchOutcome.NoFiles, null);
        }

        if (_preparation?.Get(itemId) is { } pending)
        {
            var (waiting, _) = await LookupAsync(files, ct).ConfigureAwait(false);
            return (ReleasesSearchOutcome.Started, new JellyboostReleasesSearchResult { AlreadyRunning = 1, Item = Build(itemId, files, waiting, pending) });
        }

        var (items, _) = await LookupAsync(files, ct).ConfigureAwait(false);
        var view = Build(itemId, files, items, null);
        if (items.Count > 0 && !view.Summary.CanImprove && view.Summary.Unknown == 0)
        {
            return (ReleasesSearchOutcome.AlreadyBest, new JellyboostReleasesSearchResult { Item = view });
        }

        if (_preparation is not null && files.Any(f => f.Archived))
        {
            var created = await _preparation.BeginAsync(itemId, files, userId, ct).ConfigureAwait(false);
            return (
                ReleasesSearchOutcome.Started,
                new JellyboostReleasesSearchResult
                {
                    Started = created ? 1 : 0,
                    AlreadyRunning = created ? 0 : 1,
                    Item = Build(itemId, files, items, _preparation.Get(itemId)),
                });
        }

        IReadOnlyList<ReleasesWalkTicket> tickets = await _client.StartWalksAsync(files.Select(f => f.StsPath).Take(MaxFiles).ToArray(), ct).ConfigureAwait(false);
        var after = (await LookupAsync(files, ct).ConfigureAwait(false)).Items;
        return (
            ReleasesSearchOutcome.Started,
            new JellyboostReleasesSearchResult
            {
                Started = tickets.Count(t => t.Created),
                AlreadyRunning = tickets.Count(t => !t.Created),
                Item = Build(itemId, files, after, null),
            });
    }

    /// <summary>Cancels the running walks of an item; the files stay as they are.</summary>
    /// <param name="itemId">The library item.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of walks cancelled; null when the item does not exist.</returns>
    /// <exception cref="ReleasesException">arr-releases is not configured or cannot be used.</exception>
    public async Task<int?> CancelAsync(Guid itemId, CancellationToken ct)
    {
        EnsureConfigured();
        var files = _files.Resolve(itemId);
        if (files is null)
        {
            return null;
        }

        var cancelled = 0;
        if (_preparation is not null && await _preparation.CancelAsync(itemId, ct).ConfigureAwait(false))
        {
            cancelled++;
        }

        var (_, live) = await LookupAsync(files, ct).ConfigureAwait(false);
        foreach (var walk in live.Select(i => i.Walk).Where(w => w is { IsActive: true }).DistinctBy(w => w!.Id))
        {
            if (await _client.CancelWalkAsync(walk!.Id, ct).ConfigureAwait(false))
            {
                cancelled++;
            }
        }

        return cancelled;
    }

    /// <summary>"Out of sync": puts back what the subtitle / dub steps added to the files of an item (see <see cref="IReleasesClient.RevertAsync"/>).</summary>
    /// <param name="itemId">The library item (a movie or an episode, as played).</param>
    /// <param name="kind">subs or dub; null for both.</param>
    /// <param name="user">Who reported it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>What was put back (empty: nothing was added); null when the item does not exist.</returns>
    /// <exception cref="ReleasesException">arr-releases is not configured or cannot be used.</exception>
    public async Task<IReadOnlyList<ReleasesRevert>?> RevertAsync(Guid itemId, string? kind, string? user, CancellationToken ct)
    {
        EnsureConfigured();
        var files = _files.Resolve(itemId);
        if (files is null)
        {
            return null;
        }

        // an archived file is not in the library: nothing on it was added by the steps
        var paths = files.Where(f => !f.Archived).Select(f => f.StsPath).Distinct(StringComparer.Ordinal).Take(MaxFiles).ToArray();
        return paths.Length == 0 ? [] : await _client.RevertAsync(paths, kind, user, ct).ConfigureAwait(false);
    }

    private void EnsureConfigured()
    {
        if (_connection.Get() is null)
        {
            throw new ReleasesException(ReleasesFailure.NotConfigured, "arr-releases is not configured.");
        }
    }

    /// <summary>
    /// The tier of each file: what arr-releases reports now (live); for a file it does not report, the snapshot taken when the
    /// file was archived, or else what Jellyboost works out from the tracks of the file in the library database (measured).
    /// </summary>
    private async Task<(List<TierEntry> Items, List<ReleasesItem> Live)> LookupAsync(IReadOnlyList<ReleasesFile> files, CancellationToken ct)
    {
        IReadOnlyList<ReleasesItem> live = files.Count == 0
            ? []
            : await _client.LookupAsync(files.Select(f => f.StsPath).Distinct(StringComparer.Ordinal).Take(MaxFiles).ToArray(), ct).ConfigureAwait(false);

        var entries = live.Select(i => new TierEntry(i, TierSource.Live, null)).ToList();
        var known = live.Select(i => (i.App, i.Id)).ToHashSet();
        var covered = ReleasesCoverage.Covered(files, live, _paths);

        for (var n = 0; n < files.Count && n < MaxFiles; n++)
        {
            if (covered[n])
            {
                continue;
            }

            var file = files[n];
            var added = false;

            // an archived file may be gone from the arr (and so from arr-releases): its snapshot still says which tier it had
            if (file.Archived && file.Snapshot is { Captured: true } snapshot)
            {
                foreach (var tier in snapshot.Tiers.Where(t => string.Equals(t.Path, file.StsPath, StringComparison.Ordinal)))
                {
                    if (tier.App is null || tier.ItemId is not { } id || !known.Add((tier.App, id)))
                    {
                        continue;
                    }

                    entries.Add(new TierEntry(FromSnapshot(tier), TierSource.Snapshot, snapshot.CreatedAt));
                    added = true;
                }
            }

            // otherwise the arr does not track the file (archived, or not imported): work the tier out from its tracks
            if (!added && _local is not null && await _local.MeasureAsync(file, ct).ConfigureAwait(false) is { } measured)
            {
                entries.Add(new TierEntry(measured, TierSource.Measured, null));
            }
        }

        return (entries, live.ToList());
    }

    private static ReleasesItem FromSnapshot(ArrTier tier)
    {
        var raw = tier.Raw;
        string? Text(string name) => raw is { ValueKind: System.Text.Json.JsonValueKind.Object } r && r.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
        int? Number(string name) => raw is { ValueKind: System.Text.Json.JsonValueKind.Object } r && r.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

        return new ReleasesItem
        {
            App = tier.App ?? string.Empty,
            Id = tier.ItemId ?? 0,
            Title = Text("title"),
            SeriesTitle = Text("seriesTitle"),
            Season = Number("season"),
            Episode = Number("episode"),
            OriginalLanguage = Text("originalLanguage"),
            Tier = int.TryParse(tier.Tier, out var t) ? t : null,
            EffectiveTier = int.TryParse(tier.EffectiveTier, out var e) ? e : (int.TryParse(tier.Tier, out var t2) ? t2 : null),
        };
    }

    private static JellyboostReleasesItem Build(Guid itemId, IReadOnlyList<ReleasesFile> files, List<TierEntry> entries, PreparationState? preparing)
    {
        var tiered = entries.Where(e => e.Item.EffectiveTier is not null).ToList();
        var worst = tiered.Count == 0 ? (int?)null : tiered.Max(e => e.Item.EffectiveTier!.Value);
        var active = entries.Select(e => e.Item.Walk).Where(w => w is { IsActive: true }).DistinctBy(w => w!.Id).Count();
        return new JellyboostReleasesItem
        {
            ItemId = itemId,
            FileCount = files.Count,
            ArchivedCount = files.Count(f => f.Archived),
            Source = entries.Count == 0 ? "none" : entries.Any(e => e.Source == TierSource.Live) ? "live" : entries.Any(e => e.Source == TierSource.Snapshot) ? "snapshot" : "measured",
            Preparing = preparing is null ? null : new JellyboostReleasesPreparing { Phase = preparing.Phase, Files = files.Count, FilesReady = files.Count(f => !f.Archived) },
            Ladder = entries.Any(e => IsFrench(e.Item.OriginalLanguage)) ? "french" : "standard",
            BetterTiers = worst is > 1 ? Enumerable.Range(1, worst.Value - 1).ToArray() : [],
            Summary = new JellyboostReleasesSummary
            {
                Known = entries.Count,
                Unknown = tiered.Count < entries.Count ? entries.Count - tiered.Count : 0,
                WorstTier = worst,
                CanImprove = tiered.Any(e => e.Item.EffectiveTier > 1),
                ActiveWalks = active,
                ByTier = tiered.GroupBy(e => e.Item.EffectiveTier!.Value).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), g => g.Count()),
            },
            Items = entries.Take(MaxItems).Select(e => new JellyboostReleasesTier
            {
                App = e.Item.App,
                Title = e.Item.SeriesTitle is { Length: > 0 } s ? s + (e.Item.Season is { } sn && e.Item.Episode is { } ep ? $" S{sn:00}E{ep:00}" : string.Empty) : e.Item.Title,
                Tier = e.Item.Tier,
                EffectiveTier = e.Item.EffectiveTier,
                DubStatus = e.Item.Dub?.Status,
                FromSnapshot = e.Source == TierSource.Snapshot,
                Measured = e.Source == TierSource.Measured,
                SnapshotAt = e.SnapshotAt,
                Walk = e.Item.Walk is { } w ? new JellyboostReleasesWalk { Id = w.Id, Status = w.Status, Active = w.IsActive, StartTier = w.StartTier, CurrentTier = w.CurrentTier, Attempts = w.Attempts, Progress = w.Progress, Message = w.Message } : null,
            }).ToArray(),
        };
    }

    private static bool IsFrench(string? language)
        => language?.Trim().ToLowerInvariant() is "french" or "fr" or "fre" or "fra" or "français" or "francais";

    private enum TierSource
    {
        Live,
        Snapshot,
        Measured,
    }

    private sealed record TierEntry(ReleasesItem Item, TierSource Source, DateTimeOffset? SnapshotAt);
}
