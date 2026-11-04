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

    /// <summary>Initializes a new instance of the <see cref="ReleasesService"/> class.</summary>
    /// <param name="client">The arr-releases client.</param>
    /// <param name="files">The file source.</param>
    /// <param name="connection">The connection provider (only asked whether arr-releases is configured).</param>
    public ReleasesService(IReleasesClient client, IReleasesFileSource files, IReleasesConnectionProvider connection)
    {
        _client = client;
        _files = files;
        _connection = connection;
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
        return Build(itemId, files, items);
    }

    /// <summary>Starts a walk for the files of an item.</summary>
    /// <param name="itemId">The library item.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome and the item as it is now; null when the item does not exist.</returns>
    /// <exception cref="ReleasesException">arr-releases is not configured, cannot be used or does not know the file.</exception>
    public async Task<(ReleasesSearchOutcome Outcome, JellyboostReleasesSearchResult? Result)?> SearchAsync(Guid itemId, CancellationToken ct)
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

        var (items, live) = await LookupAsync(files, ct).ConfigureAwait(false);
        var view = Build(itemId, files, items);
        if (live.Count > 0 && !view.Summary.CanImprove && view.Summary.Unknown == 0)
        {
            return (ReleasesSearchOutcome.AlreadyBest, new JellyboostReleasesSearchResult { Item = view });
        }

        IReadOnlyList<ReleasesWalkTicket> tickets;
        try
        {
            tickets = await _client.StartWalksAsync(files.Select(f => f.StsPath).Take(MaxFiles).ToArray(), ct).ConfigureAwait(false);
        }
        catch (ReleasesException e) when (e.Failure == ReleasesFailure.NotFound && files.Any(f => f.Archived))
        {
            throw new ReleasesException(ReleasesFailure.NotFound, "arr-releases no longer knows this archived file. Restore it from the archive first, then search again.");
        }

        var after = (await LookupAsync(files, ct).ConfigureAwait(false)).Items;
        return (
            ReleasesSearchOutcome.Started,
            new JellyboostReleasesSearchResult
            {
                Started = tickets.Count(t => t.Created),
                AlreadyRunning = tickets.Count(t => !t.Created),
                Item = Build(itemId, files, after),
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

        var (_, live) = await LookupAsync(files, ct).ConfigureAwait(false);
        var cancelled = 0;
        foreach (var walk in live.Select(i => i.Walk).Where(w => w is { IsActive: true }).DistinctBy(w => w!.Id))
        {
            if (await _client.CancelWalkAsync(walk!.Id, ct).ConfigureAwait(false))
            {
                cancelled++;
            }
        }

        return cancelled;
    }

    private void EnsureConfigured()
    {
        if (_connection.Get() is null)
        {
            throw new ReleasesException(ReleasesFailure.NotConfigured, "arr-releases is not configured.");
        }
    }

    /// <summary>Items by arr-releases now (live), plus the snapshots of archived files that arr-releases does not report any more.</summary>
    private async Task<(List<TierEntry> Items, List<ReleasesItem> Live)> LookupAsync(IReadOnlyList<ReleasesFile> files, CancellationToken ct)
    {
        IReadOnlyList<ReleasesItem> live = files.Count == 0
            ? []
            : await _client.LookupAsync(files.Select(f => f.StsPath).Distinct(StringComparer.Ordinal).Take(MaxFiles).ToArray(), ct).ConfigureAwait(false);

        var entries = live.Select(i => new TierEntry(i, false, null)).ToList();
        var known = live.Select(i => (i.App, i.Id)).ToHashSet();

        // an archived file may be gone from the arr (and so from arr-releases): its snapshot still says which tier it had
        foreach (var file in files.Where(f => f.Archived && f.Snapshot is { Captured: true }))
        {
            foreach (var tier in file.Snapshot!.Tiers.Where(t => string.Equals(t.Path, file.StsPath, StringComparison.Ordinal)))
            {
                if (tier.App is null || tier.ItemId is not { } id || !known.Add((tier.App, id)))
                {
                    continue;
                }

                entries.Add(new TierEntry(FromSnapshot(tier), true, file.Snapshot.CreatedAt));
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

    private static JellyboostReleasesItem Build(Guid itemId, IReadOnlyList<ReleasesFile> files, List<TierEntry> entries)
    {
        var tiered = entries.Where(e => e.Item.EffectiveTier is not null).ToList();
        var worst = tiered.Count == 0 ? (int?)null : tiered.Max(e => e.Item.EffectiveTier!.Value);
        var active = entries.Select(e => e.Item.Walk).Where(w => w is { IsActive: true }).DistinctBy(w => w!.Id).Count();
        return new JellyboostReleasesItem
        {
            ItemId = itemId,
            FileCount = files.Count,
            ArchivedCount = files.Count(f => f.Archived),
            Source = entries.Count == 0 ? "none" : entries.All(e => e.FromSnapshot) ? "snapshot" : "live",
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
                FromSnapshot = e.FromSnapshot,
                SnapshotAt = e.SnapshotAt,
                Walk = e.Item.Walk is { } w ? new JellyboostReleasesWalk { Id = w.Id, Status = w.Status, Active = w.IsActive, StartTier = w.StartTier, CurrentTier = w.CurrentTier, Attempts = w.Attempts, Progress = w.Progress, Message = w.Message } : null,
            }).ToArray(),
        };
    }

    private static bool IsFrench(string? language)
        => language?.Trim().ToLowerInvariant() is "french" or "fr" or "fre" or "fra" or "français" or "francais";

    private sealed record TierEntry(ReleasesItem Item, bool FromSnapshot, DateTimeOffset? SnapshotAt);
}
