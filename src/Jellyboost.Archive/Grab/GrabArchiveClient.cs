using System.Text.Json;
using Jellyboost.Grab;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive.Grab;

/// <summary>Default <see cref="IGrabArchiveClient"/>, over the shared <see cref="IGrabClient"/>.</summary>
public sealed class GrabArchiveClient : IGrabArchiveClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IGrabClient _grab;
    private readonly GrabLtsGuard? _guard;
    private readonly GrabArchiveOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    /// <summary>Initializes a new instance of the <see cref="GrabArchiveClient"/> class.</summary>
    /// <param name="grab">The jellyboost-grab client.</param>
    /// <param name="options">Options.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="guard">Refuses LTS paths; null = no LTS configured.</param>
    /// <param name="time">Clock.</param>
    public GrabArchiveClient(IGrabClient grab, GrabArchiveOptions options, ILogger<GrabArchiveClient> logger, GrabLtsGuard? guard = null, TimeProvider? time = null)
    {
        _grab = grab;
        _options = options;
        _logger = logger;
        _guard = guard;
        _time = time ?? TimeProvider.System;
    }

    // ---- Title (original language, rescan) -------------------------------------------------------

    /// <inheritdoc />
    public async Task<GrabTitleInfo?> FindTitleAsync(GrabTitleQuery query, CancellationToken ct = default)
    {
        try
        {
            return await FindSummaryAsync(query, ct).ConfigureAwait(false) is { } hit ? new GrabTitleInfo(hit.Id, hit.Kind, hit.Name, hit.OriginalLanguage) : null;
        }
        catch (GrabException e) when (e.Failure != GrabFailure.LtsPath)
        {
            throw new GrabUnavailableException(ReasonOf(e), e.Message);
        }
    }

    /// <inheritdoc />
    public async Task<bool> RescanTitleAsync(GrabTitleQuery query, CancellationToken ct = default)
    {
        try
        {
            return await FindSummaryAsync(query, ct).ConfigureAwait(false) is { } hit
                && await _grab.RescanAsync(hit.Id, ct).ConfigureAwait(false);
        }
        catch (GrabException e) when (e.Failure != GrabFailure.LtsPath)
        {
            _logger.LogInformation("jellyboost-grab rescan skipped: {Message}", e.Message);
            return false;
        }
    }

    private async Task<GrabTitleSummary?> FindSummaryAsync(GrabTitleQuery query, CancellationToken ct)
    {
        if (query.Path is not null)
        {
            _guard?.Ensure(query.Path);
        }

        if (query.TmdbId is > 0)
        {
            var hit = (await _grab.GetTitlesAsync(query.Kind, query.TmdbId, null, ct).ConfigureAwait(false)).FirstOrDefault(t => t.TmdbId == query.TmdbId);
            if (hit is not null)
            {
                return hit;
            }
        }

        if (query.Path is not null)
        {
            var known = (await _grab.LookupAsync([query.Path], ct).ConfigureAwait(false)).FirstOrDefault(i => i.TitleId is not null);
            if (known?.TitleId is { } id)
            {
                return await _grab.GetTitleAsync(id, ct).ConfigureAwait(false);
            }
        }

        return null;
    }

    // ---- Snapshot --------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<GrabSnapshot> SnapshotAsync(GrabTarget target, CancellationToken ct = default)
    {
        foreach (var p in target.Paths)
        {
            _guard?.Ensure(p);
        }

        var now = _time.GetUtcNow();
        try
        {
            if (!_grab.IsConfigured)
            {
                return Skipped(target, now, GrabSkipReason.Unconfigured, "jellyboost-grab is not configured.");
            }

            return await CaptureAsync(target, now, ct).ConfigureAwait(false);
        }
        catch (GrabException e) when (e.Failure != GrabFailure.LtsPath)
        {
            return Skipped(target, now, ReasonOf(e), e.Message);
        }
    }

    private static GrabSnapshot Skipped(GrabTarget target, DateTimeOffset now, GrabSkipReason reason, string message)
        => new() { Captured = false, SkipReason = reason, SkipMessage = message, CreatedAt = now, Target = target };

    private async Task<GrabSnapshot> CaptureAsync(GrabTarget target, DateTimeOffset now, CancellationToken ct)
    {
        var lookup = target.Paths.Count == 0 ? [] : await _grab.LookupAsync(target.Paths, ct).ConfigureAwait(false);
        var known = lookup.Where(i => i.Known).ToList();

        var titleIds = known.Select(i => i.TitleId!.Value).Distinct().ToList();
        int? titleId = null;
        if (target.TmdbId is > 0)
        {
            titleId = (await _grab.GetTitlesAsync(target.Kind, target.TmdbId, null, ct).ConfigureAwait(false)).FirstOrDefault(t => t.TmdbId == target.TmdbId)?.Id;
        }

        if (titleId is not null && titleIds.Any(id => id != titleId))
        {
            return Skipped(target, now, GrabSkipReason.Ambiguous, "The files belong to more than one title.");
        }

        if (titleId is null)
        {
            if (titleIds.Count > 1)
            {
                return Skipped(target, now, GrabSkipReason.Ambiguous, "The files belong to more than one title.");
            }

            titleId = titleIds.Cast<int?>().FirstOrDefault();
        }

        if (titleId is null || await _grab.GetTitleAsync(titleId.Value, ct).ConfigureAwait(false) is not { } title)
        {
            return Skipped(target, now, GrabSkipReason.NotInGrab, "jellyboost-grab has no title for these files.");
        }

        var tiers = _options.IncludeTier ? known.Select(TierOf).ToList() : [];
        var tierMessage = !_options.IncludeTier ? "Tier lookup disabled." : known.Count == 0 ? "jellyboost-grab knows none of these files." : null;
        return title.IsSeries
            ? SeriesSnapshot(target, now, title, known, tiers, tierMessage)
            : MovieSnapshot(target, now, title, await FilesOfAsync(title.Id, ct).ConfigureAwait(false), known, tiers, tierMessage);
    }

    private async Task<IReadOnlyList<GrabFileSummary>> FilesOfAsync(int titleId, CancellationToken ct)
        => (await _grab.GetFilesAsync(titleId, ct).ConfigureAwait(false)).Where(f => f.State == "current").ToList();

    private static GrabSnapshot MovieSnapshot(GrabTarget target, DateTimeOffset now, GrabTitle title, IReadOnlyList<GrabFileSummary> current, List<GrabLookupItem> known, List<GrabTier> tiers, string? tierMessage)
    {
        var fileId = known.Select(i => i.FileId).FirstOrDefault(i => i is not null);
        var file = current.FirstOrDefault(f => f.Id == fileId) ?? current.FirstOrDefault();
        return new GrabSnapshot
        {
            Captured = true,
            CreatedAt = now,
            Target = target,
            Title = new GrabTitleSnapshot(title.Id, title.Kind, title.TmdbId, title.Name, title.Wanted, [], file is null ? [] : [FileInfoOf(file)]),
            Tiers = tiers,
            TierSkipMessage = tierMessage,
        };
    }

    private static GrabSnapshot SeriesSnapshot(GrabTarget target, DateTimeOffset now, GrabTitle title, List<GrabLookupItem> known, List<GrabTier> tiers, string? tierMessage)
    {
        var all = title.Episodes.Items;
        var wanted = new Dictionary<int, GrabEpisode>();

        // the episodes of the files (a multi-episode file stands for several), then the ones named by number
        var fileIds = known.Select(i => i.FileId).OfType<int>().ToHashSet();
        foreach (var e in all.Where(e => e.File is not null && fileIds.Contains(e.File.Id)))
        {
            wanted[e.Id] = e;
        }

        foreach (var id in known.Select(i => i.EpisodeId).OfType<int>())
        {
            if (all.FirstOrDefault(e => e.Id == id) is { } e)
            {
                wanted[e.Id] = e;
            }
        }

        foreach (var e in all.Where(e => target.Episodes.Contains(new GrabEpisodeRef(e.Season, e.Episode))))
        {
            wanted[e.Id] = e;
        }

        if (wanted.Count == 0)
        {
            return Skipped(target, now, GrabSkipReason.NotInGrab, "jellyboost-grab has no episode for these files.");
        }

        var files = wanted.Values.Select(e => e.File).OfType<GrabFileSummary>().DistinctBy(f => f.Id).OrderBy(f => f.Id).Select(FileInfoOf).ToList();
        return new GrabSnapshot
        {
            Captured = true,
            CreatedAt = now,
            Target = target,
            Title = new GrabTitleSnapshot(
                title.Id,
                title.Kind,
                title.TmdbId,
                title.Name,
                title.Wanted,
                wanted.Values.OrderBy(e => e.Season).ThenBy(e => e.Episode).Select(e => new GrabEpisodeSnapshot(e.Id, e.Season, e.Episode, e.Wanted, e.File?.Id)).ToList(),
                files),
            Tiers = tiers,
            TierSkipMessage = tierMessage,
        };
    }

    private static GrabFileInfo FileInfoOf(GrabFileSummary f) => new(f.Id, f.Path, f.Tier, f.TierLabel, f.Size, f.SceneName);

    private static GrabTier TierOf(GrabLookupItem i)
        => new(i.Path, i.Tier, i.TierLabel, i.TitleId, i.EpisodeId, i.FileId, JsonSerializer.SerializeToElement(i, Json));

    // ---- Unmonitor and prune ---------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<GrabOperationResult> UnmonitorAsync(GrabSnapshot snapshot, CancellationToken ct = default)
    {
        if (snapshot is not { Captured: true, Title: { } title })
        {
            return NoSnapshot(snapshot);
        }

        try
        {
            await SetWantedAsync(title, false, ct).ConfigureAwait(false);
        }
        catch (GrabException e) when (e.Failure != GrabFailure.LtsPath)
        {
            return new GrabOperationResult(GrabOutcome.Skipped, ReasonOf(e), e.Message, false, null, [], snapshot);
        }

        return new GrabOperationResult(GrabOutcome.Done, null, null, false, null, [], snapshot with { Unmonitored = true });
    }

    /// <inheritdoc />
    public async Task<GrabOperationResult> PruneAsync(GrabSnapshot snapshot, bool deleteFiles, CancellationToken ct = default)
    {
        if (snapshot is not { Captured: true, Title: { } title })
        {
            return NoSnapshot(snapshot);
        }

        try
        {
            await SetWantedAsync(title, false, ct).ConfigureAwait(false);
            if (deleteFiles)
            {
                foreach (var file in title.Files)
                {
                    // a file the service no longer has is gone already
                    await _grab.DeleteFileAsync(file.FileId, ct).ConfigureAwait(false);
                }
            }
        }
        catch (GrabException e) when (e.Failure != GrabFailure.LtsPath)
        {
            return new GrabOperationResult(GrabOutcome.Skipped, ReasonOf(e), e.Message, false, null, [], snapshot);
        }

        return new GrabOperationResult(GrabOutcome.Done, null, null, false, null, [], snapshot with { Unmonitored = true });
    }

    private static GrabOperationResult NoSnapshot(GrabSnapshot snapshot)
        => new(GrabOutcome.Skipped, GrabSkipReason.NoSnapshot, "The snapshot was skipped; call SnapshotAsync(snapshot.Target) again.", false, null, [], snapshot);

    /// <summary>A movie is wanted or not; a series only changes its archived episodes (to <paramref name="wanted"/>, or to what they were).</summary>
    private Task SetWantedAsync(GrabTitleSnapshot title, bool? wanted, CancellationToken ct)
    {
        if (title.Kind != "series")
        {
            return _grab.PatchTitleAsync(title.TitleId, new GrabPatch { Wanted = wanted ?? title.TitleWanted }, ct);
        }

        if (title.Episodes.Count == 0)
        {
            return Task.CompletedTask;
        }

        var episodes = title.Episodes.ToDictionary(e => e.EpisodeId.ToString(System.Globalization.CultureInfo.InvariantCulture), e => wanted ?? e.Wanted);
        return _grab.PatchTitleAsync(title.TitleId, new GrabPatch { Episodes = episodes }, ct);
    }

    // ---- Restore ---------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<GrabOperationResult> RestoreAsync(GrabSnapshot snapshot, CancellationToken ct = default)
    {
        if (snapshot is not { Captured: true, Title: { } title })
        {
            return NoSnapshot(snapshot);
        }

        var problems = new List<string>();
        try
        {
            // the files are measured again before anything is wanted again: a wanted title with no file would be searched for
            var rescanned = await _grab.RescanAsync(title.TitleId, ct).ConfigureAwait(false);
            if (!rescanned)
            {
                problems.Add($"jellyboost-grab no longer has title {title.TitleId}.");
                return new GrabOperationResult(GrabOutcome.Skipped, GrabSkipReason.NotInGrab, problems[0], false, null, problems, snapshot);
            }

            bool? verified = null;
            if (_options.VerifyRestore)
            {
                verified = await VerifyAsync(title, problems, ct).ConfigureAwait(false);
            }

            await SetWantedAsync(title, null, ct).ConfigureAwait(false);
            return new GrabOperationResult(GrabOutcome.Done, null, null, true, verified, problems, snapshot with { Unmonitored = false });
        }
        catch (GrabException e) when (e.Failure != GrabFailure.LtsPath)
        {
            return new GrabOperationResult(GrabOutcome.Skipped, ReasonOf(e), e.Message, false, null, problems, snapshot);
        }
    }

    private async Task<bool> VerifyAsync(GrabTitleSnapshot title, List<string> problems, CancellationToken ct)
    {
        if (await _grab.GetTitleAsync(title.TitleId, ct).ConfigureAwait(false) is not { } now)
        {
            problems.Add($"Title {title.TitleId} no longer exists in jellyboost-grab.");
            return false;
        }

        if (title.Kind != "series")
        {
            if (!now.HasFile)
            {
                problems.Add("The movie file was not found again.");
            }

            return problems.Count == 0;
        }

        var episodes = now.Episodes.Items.ToDictionary(e => e.Id);
        foreach (var e in title.Episodes.Where(e => e.FileId is not null))
        {
            if (!episodes.TryGetValue(e.EpisodeId, out var after))
            {
                problems.Add($"Episode {e.EpisodeId} (S{e.Season:00}E{e.Episode:00}) is missing: its id changed.");
            }
            else if (after.File is null)
            {
                problems.Add($"Episode {e.EpisodeId} (S{e.Season:00}E{e.Episode:00}) has no file after the rescan.");
            }
        }

        return problems.Count == 0;
    }

    private static GrabSkipReason ReasonOf(GrabException e) => e.Failure switch
    {
        GrabFailure.NotConfigured => GrabSkipReason.Unconfigured,
        GrabFailure.Unreachable => GrabSkipReason.Unreachable,
        GrabFailure.NotFound => GrabSkipReason.NotInGrab,
        _ => GrabSkipReason.HttpError,
    };
}
