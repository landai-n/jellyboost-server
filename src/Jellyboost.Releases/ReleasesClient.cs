using System.Globalization;
using Jellyboost.Grab;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Releases;

/// <summary>
/// What the "better version" feature asks of jellyboost-grab, in its own terms: files with their tier and any upgrade running,
/// searches for a better version, cancelling one, and putting back what a merge added. <see cref="GrabReleasesClient"/> maps them
/// onto the API of jellyboost-grab.
/// </summary>
public interface IReleasesClient
{
    /// <summary>Looks up the files at Jellyfin paths (<c>POST /lookup</c>), with their titles and the upgrades running for them.</summary>
    /// <param name="paths">Library (STS) paths; never an archive path.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The files jellyboost-grab knows at these paths.</returns>
    Task<IReadOnlyList<ReleasesItem>> LookupAsync(IReadOnlyList<string> paths, CancellationToken ct);

    /// <summary>
    /// Asks jellyboost-grab for a better version of the files at Jellyfin paths (<c>POST /titles/{id}/upgrade</c>): each item below
    /// tier 1 is searched at grab's next tick, replaced only by a release expected better (a season stays one release), else given a
    /// missing dub or subtitles. One path always asks; several ask for those not at the best tier. A single episode is asked alone,
    /// several episodes of a season as a season. (A manual search with download, which this used, took a season of present episodes
    /// for missing ones and downloaded whole packs only to reject them.)
    /// </summary>
    /// <param name="paths">Library (STS) paths; never an archive path.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>What the searches did.</returns>
    Task<ReleasesSearchSummary> StartSearchesAsync(IReadOnlyList<string> paths, CancellationToken ct);

    /// <summary>
    /// Cancels a search: one that is downloading (<c>DELETE /downloads/{id}</c>), or one asked for and not downloading yet
    /// (a negative walk id, minus the title id: <c>DELETE /titles/{id}/upgrade</c>). The current file is kept.
    /// </summary>
    /// <param name="walkId">The walk id: the download id, or minus the title id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>False when no such download is running.</returns>
    Task<bool> CancelWalkAsync(int walkId, CancellationToken ct);

    /// <summary>
    /// "Out of sync": puts the file from before the last replacement back (<c>POST /files/{id}/restore</c>) for each file at the
    /// Jellyfin paths that was replaced. This is coarser than what it replaces: it cannot undo just the subtitles or just the dub
    /// (it puts back the whole previous file, so <paramref name="kind"/> only labels the answer), the reporter is not recorded, and
    /// the donor release is not blocklisted, so the next merge may pick it again.
    /// </summary>
    /// <param name="paths">Library (STS) paths.</param>
    /// <param name="kind">subs or dub as reported by the player; null for both.</param>
    /// <param name="user">Who reported it (not recorded).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>What was put back; empty when nothing was replaced at these files.</returns>
    Task<IReadOnlyList<ReleasesRevert>> RevertAsync(IReadOnlyList<string> paths, string? kind, string? user, CancellationToken ct);
}

/// <summary><see cref="IReleasesClient"/> over the shared <see cref="IGrabClient"/>.</summary>
public sealed class GrabReleasesClient : IReleasesClient
{
    /// <summary>The most searches one request starts.</summary>
    public const int MaxSearches = 20;

    private readonly IGrabClient _grab;
    private readonly ILogger<GrabReleasesClient> _logger;

    /// <summary>Initializes a new instance of the <see cref="GrabReleasesClient"/> class.</summary>
    /// <param name="grab">The jellyboost-grab client.</param>
    /// <param name="logger">The logger.</param>
    public GrabReleasesClient(IGrabClient grab, ILogger<GrabReleasesClient> logger)
    {
        _grab = grab;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReleasesItem>> LookupAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var known = (await _grab.LookupAsync(paths, ct).ConfigureAwait(false)).Where(i => i.Known).ToList();
        if (known.Count == 0)
        {
            return [];
        }

        var titles = new Dictionary<int, GrabTitle?>();
        foreach (var id in known.Select(i => i.TitleId!.Value).Distinct())
        {
            titles[id] = await _grab.GetTitleAsync(id, ct).ConfigureAwait(false);
        }

        var downloads = await FollowedDownloadsAsync(ct).ConfigureAwait(false);
        return known.Select(i => ItemOf(i, titles[i.TitleId!.Value], downloads)).ToList();
    }

    /// <inheritdoc />
    public async Task<ReleasesSearchSummary> StartSearchesAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var known = (await _grab.LookupAsync(paths, ct).ConfigureAwait(false)).Where(i => i.Known).ToList();
        if (known.Count == 0)
        {
            throw new GrabException(GrabFailure.NotFound, "jellyboost-grab does not know this file.");
        }

        // one path always searches; several only those that can be improved
        var wanted = known.Count == 1 ? known : known.Where(i => i.Tier is null or > 1).ToList();
        var downloads = await FollowedDownloadsAsync(ct).ConfigureAwait(false);
        var already = wanted.Where(i => Running(downloads, i) is not null).ToList();
        var todo = wanted.Except(already).ToList();

        var started = 0;
        var nothing = 0;
        var searches = 0;
        foreach (var byTitle in todo.GroupBy(i => i.TitleId!.Value))
        {
            var title = await _grab.GetTitleAsync(byTitle.Key, ct).ConfigureAwait(false);
            var numbers = (title?.Episodes.Items ?? []).ToDictionary(e => e.Id);
            if (title is not { IsSeries: true })
            {
                searches++;
                (started, nothing) = Asked(await _grab.RequestUpgradeAsync(byTitle.Key, null, null, ct).ConfigureAwait(false), started, nothing);
                continue;
            }

            foreach (var season in byTitle.GroupBy(i => i.EpisodeId is { } e && numbers.TryGetValue(e, out var ep) ? ep.Season : (int?)null))
            {
                if (++searches > MaxSearches)
                {
                    _logger.LogInformation("Searching for a better version stops after {Max} searches", MaxSearches);
                    return new ReleasesSearchSummary(started, already.Count, nothing);
                }

                var episode = season.Count() == 1 && season.First().EpisodeId is { } id && numbers.TryGetValue(id, out var only) ? only.Episode : (int?)null;
                (started, nothing) = Asked(await _grab.RequestUpgradeAsync(byTitle.Key, season.Key, episode, ct).ConfigureAwait(false), started, nothing);
            }
        }

        return new ReleasesSearchSummary(started, already.Count, nothing);
    }

    /// <inheritdoc />
    public Task<bool> CancelWalkAsync(int walkId, CancellationToken ct)
        => walkId < 0 ? _grab.CancelUpgradeAsync(-walkId, ct) : _grab.CancelDownloadAsync(walkId, false, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReleasesRevert>> RevertAsync(IReadOnlyList<string> paths, string? kind, string? user, CancellationToken ct)
    {
        var known = (await _grab.LookupAsync(paths, ct).ConfigureAwait(false)).Where(i => i.Known).ToList();
        var done = new List<ReleasesRevert>();
        foreach (var byTitle in known.GroupBy(i => i.TitleId!.Value))
        {
            var files = await _grab.GetFilesAsync(byTitle.Key, ct).ConfigureAwait(false);
            foreach (var item in byTitle)
            {
                if (ReplacedBy(files, item) is { } replaced && await _grab.RestoreFileAsync(replaced.Id, ct).ConfigureAwait(false))
                {
                    done.Add(new ReleasesRevert { Id = replaced.Id, Kind = kind ?? "file", Lang = null, Status = "reverted" });
                }
            }
        }

        return done;
    }

    /// <summary>
    /// The file that <paramref name="item"/> replaced: the latest replaced file of the same episode (a movie: of the title).
    /// Replacements form a chain, so the replaced file created last was the last one replaced. Without the episode of each file
    /// (an optional field) a series cannot be paired, and nothing is put back rather than the wrong episode.
    /// </summary>
    internal static GrabFileSummary? ReplacedBy(IReadOnlyList<GrabFileSummary> files, GrabLookupItem item)
    {
        var replaced = files.Where(f => f.State == "replaced");
        if (item.EpisodeId is { } episode)
        {
            replaced = replaced.Where(f => f.EpisodeId == episode);
        }

        return replaced.OrderByDescending(f => f.Id).FirstOrDefault();
    }

    // an upgrade asked for at least one item counts as started: grab searches it at its next tick (the panel follows it as
    // a search running); none below tier 1 counts as nothing better
    private static (int Started, int Nothing) Asked(int items, int started, int nothing)
        => items > 0 ? (started + 1, nothing) : (started, nothing + 1);

    private static GrabDownload? Running(IReadOnlyList<GrabDownload> downloads, GrabLookupItem item)
        => downloads.FirstOrDefault(d => d.TitleId == item.TitleId && (d.EpisodeIds.Count == 0 || item.EpisodeId is null || d.EpisodeIds.Contains(item.EpisodeId.Value)));

    private static ReleasesItem ItemOf(GrabLookupItem file, GrabTitle? title, IReadOnlyList<GrabDownload> downloads)
    {
        var episode = file.EpisodeId is { } id ? title?.Episodes.Items.FirstOrDefault(e => e.Id == id) : null;
        var running = Running(downloads, file);
        return new ReleasesItem
        {
            Kind = title?.Kind ?? (episode is null ? "movie" : "series"),
            Id = file.FileId!.Value,
            TitleId = file.TitleId,
            EpisodeId = file.EpisodeId,
            Title = episode is null ? title?.Name : episode.Name,
            SeriesTitle = episode is null ? null : title?.Name,
            Season = episode?.Season,
            Episode = episode?.Episode,
            Path = file.Path,
            OriginalLanguage = title?.OriginalLanguage,
            Tier = file.Tier,
            EffectiveTier = file.EffectiveTier ?? file.Tier,
            Walk = running is not null ? WalkOf(running, file.Tier) : title is not null && IsAsked(title, episode) ? Searching(title, file.Tier) : null,
        };
    }

    // what the panel follows: an upgrade's download, or a donor bringing the file a missing audio or subtitle track
    private async Task<List<GrabDownload>> FollowedDownloadsAsync(CancellationToken ct)
        => (await _grab.GetDownloadsAsync(true, null, ct).ConfigureAwait(false))
            .Where(d => d.Purpose is "upgrade" or "donor" && d.IsActive).ToList();

    // whether a better version is asked for this very item (a series: this episode, not any of the title's)
    private static bool IsAsked(GrabTitle title, GrabEpisode? episode)
        => title.Schedule.Any(s => s.UpgradeRequestedAt is not null
            && (episode is null ? s.Season == -1 : s.Season == episode.Season && s.Episode == episode.Episode));

    // a better version asked for and nothing downloading for it yet: grab searches, or adds a dub or subtitles; it runs
    // until grab settles the request, so the panel keeps looking
    private static ReleasesWalk Searching(GrabTitle title, int? tier) => new()
    {
        Id = -title.Id,
        Status = "searching",
        StartTier = tier,
        CurrentTier = tier,
        Message = "searching",
    };

    // a donor is cancelled with the upgrade it works for (grab then stops it and starts no other)
    private static ReleasesWalk WalkOf(GrabDownload d, int? tier) => new()
    {
        Id = d.Purpose == "donor" ? -d.TitleId : d.Id,
        Status = d.State switch
        {
            "completed" => "verifying",
            "importing" => "importing",
            "downloading" => "downloading",
            _ => "queued",
        },
        StartTier = tier,
        CurrentTier = tier,
        Progress = Math.Round(d.Fraction * 100, 1),
        Message = d.ExpectedTierLabel is { Length: > 0 } label ? $"{d.Title} ({label})" : d.Title,
    };
}
