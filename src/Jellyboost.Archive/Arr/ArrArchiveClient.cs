using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive.Arr;

/// <summary>Default <see cref="IArrArchiveClient"/>.</summary>
public sealed class ArrArchiveClient : IArrArchiveClient
{
    private readonly ArrApi _api;
    private readonly IArrConnectionProvider _connections;
    private readonly ArrPathMapper _paths;
    private readonly ArrArchiveOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    /// <summary>Initializes a new instance of the <see cref="ArrArchiveClient"/> class.</summary>
    /// <param name="http">HTTP client factory (client name <see cref="ArrArchiveOptions.HttpClientName"/>).</param>
    /// <param name="connections">Connection settings provider.</param>
    /// <param name="paths">Path mapper (includes the LTS guard).</param>
    /// <param name="options">Options.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="time">Clock.</param>
    public ArrArchiveClient(
        IHttpClientFactory http,
        IArrConnectionProvider connections,
        ArrPathMapper paths,
        ArrArchiveOptions options,
        ILogger<ArrArchiveClient> logger,
        TimeProvider? time = null)
    {
        _connections = connections;
        _paths = paths;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _api = new ArrApi(http, connections, options, logger);
    }

    // ---- Resolve ---------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<ArrResolvedPath?> ResolveAsync(string jellyfinPath, CancellationToken ct = default)
    {
        var kind = _paths.DetectService(jellyfinPath);
        _paths.Guard.Ensure(jellyfinPath);
        if (kind is null)
        {
            throw new ArrUnavailableException(ArrSkipReason.PathNotMapped, "No Radarr/Sonarr path mapping covers " + jellyfinPath);
        }

        try
        {
            return kind == ArrServiceKind.Radarr
                ? (await ResolveMovieAsync(jellyfinPath, null, null, ct).ConfigureAwait(false))?.Resolved
                : (await ResolveSeriesFileAsync(jellyfinPath, null, ct).ConfigureAwait(false))?.Resolved;
        }
        catch (ArrException e)
        {
            throw new ArrUnavailableException(e.Reason, e.Message);
        }
        catch (ArrPathNotMappedException e)
        {
            throw new ArrUnavailableException(ArrSkipReason.PathNotMapped, e.Message);
        }
    }

    private sealed record MovieHit(JsonNode Movie, JsonNode? File, ArrResolvedPath Resolved);

    private sealed record SeriesFileHit(JsonNode Series, JsonNode File, IReadOnlyList<JsonNode> Episodes, ArrResolvedPath Resolved);

    private async Task<JsonNode?> FindMovieAsync(string? arrFile, int? tmdbId, string? imdbId, CancellationToken ct)
    {
        JsonNode? movie = null;
        if (tmdbId is > 0)
        {
            movie = (await _api.GetAsync(ArrServiceKind.Radarr, $"movie?tmdbId={tmdbId}", ct).ConfigureAwait(false) as JsonArray)?.FirstOrDefault();
        }

        if (movie is null && (arrFile is not null || !string.IsNullOrEmpty(imdbId)))
        {
            var all = await _api.GetAsync(ArrServiceKind.Radarr, "movie", ct).ConfigureAwait(false) as JsonArray;
            movie = all?.Where(m => m is not null && (
                    (arrFile is not null && InFolder(arrFile, S(m, "path")))
                    || (!string.IsNullOrEmpty(imdbId) && string.Equals(S(m, "imdbId"), imdbId, StringComparison.OrdinalIgnoreCase))))
                .OrderByDescending(m => S(m, "path")?.Length ?? 0)
                .FirstOrDefault();
        }

        return movie;
    }

    private async Task<MovieHit?> ResolveMovieAsync(string? jellyfinPath, int? tmdbId, string? imdbId, CancellationToken ct)
    {
        string? arrFile = jellyfinPath is null ? null : _paths.ToArr(ArrServiceKind.Radarr, jellyfinPath);
        var movie = await FindMovieAsync(arrFile, tmdbId, imdbId, ct).ConfigureAwait(false);

        if (movie is null)
        {
            return null;
        }

        var movieId = I(movie, "id")!.Value;
        var folder = ArrPathMapper.Normalize(S(movie, "path") ?? string.Empty);
        var files = await _api.GetAsync(ArrServiceKind.Radarr, $"moviefile?movieId={movieId}", ct).ConfigureAwait(false) as JsonArray;
        JsonNode? file = null;
        if (arrFile is not null)
        {
            file = files?.FirstOrDefault(f => f is not null && (
                string.Equals(ArrPathMapper.Normalize(S(f, "path") ?? string.Empty), arrFile, StringComparison.Ordinal)
                || (folder.Length > 0 && string.Equals(Relative(arrFile, folder), S(f, "relativePath"), StringComparison.Ordinal))));
        }
        else
        {
            file = files?.FirstOrDefault();
        }

        var rel = file is not null ? S(file, "relativePath") ?? string.Empty : (arrFile is not null ? Relative(arrFile, folder) : string.Empty);
        return new MovieHit(movie, file, new ArrResolvedPath(ArrServiceKind.Radarr, movieId, null, file is null ? null : I(file, "id"), [], folder, rel ?? string.Empty));
    }

    private async Task<(JsonNode Series, string ArrFolder)?> FindSeriesAsync(string? jellyfinPath, int? tvdbId, CancellationToken ct)
    {
        JsonNode? series = null;
        if (tvdbId is > 0)
        {
            series = (await _api.GetAsync(ArrServiceKind.Sonarr, $"series?tvdbId={tvdbId}", ct).ConfigureAwait(false) as JsonArray)?.FirstOrDefault();
        }

        if (series is null && jellyfinPath is not null)
        {
            var arrFile = _paths.ToArr(ArrServiceKind.Sonarr, jellyfinPath);
            var all = await _api.GetAsync(ArrServiceKind.Sonarr, "series", ct).ConfigureAwait(false) as JsonArray;
            series = all?.Where(s => s is not null && InFolder(arrFile, S(s, "path")))
                .OrderByDescending(s => S(s, "path")?.Length ?? 0)
                .FirstOrDefault();
        }

        return series is null ? null : (series, ArrPathMapper.Normalize(S(series, "path") ?? string.Empty));
    }

    private async Task<SeriesFileHit?> ResolveSeriesFileAsync(string jellyfinPath, int? tvdbId, CancellationToken ct)
    {
        var found = await FindSeriesAsync(jellyfinPath, tvdbId, ct).ConfigureAwait(false);
        if (found is null)
        {
            return null;
        }

        return await MatchFileAsync(found.Value.Series, found.Value.ArrFolder, jellyfinPath, ct).ConfigureAwait(false);
    }

    private async Task<SeriesFileHit?> MatchFileAsync(JsonNode series, string folder, string jellyfinPath, CancellationToken ct)
    {
        var seriesId = I(series, "id")!.Value;
        var arrFile = _paths.ToArr(ArrServiceKind.Sonarr, jellyfinPath);
        var rel = Relative(arrFile, folder);
        var files = await _api.GetAsync(ArrServiceKind.Sonarr, $"episodefile?seriesId={seriesId}", ct).ConfigureAwait(false) as JsonArray;
        var file = files?.FirstOrDefault(f => f is not null && (
            string.Equals(S(f, "relativePath"), rel, StringComparison.Ordinal)
            || string.Equals(ArrPathMapper.Normalize(S(f, "path") ?? string.Empty), arrFile, StringComparison.Ordinal)));
        if (file is null)
        {
            return null;
        }

        var fileId = I(file, "id")!.Value;
        var episodes = (await _api.GetAsync(ArrServiceKind.Sonarr, $"episode?seriesId={seriesId}", ct).ConfigureAwait(false) as JsonArray)
            ?.Where(e => e is not null && I(e, "episodeFileId") == fileId).Select(e => e!).ToList() ?? [];
        return new SeriesFileHit(series, file, episodes, new ArrResolvedPath(
            ArrServiceKind.Sonarr, null, seriesId, fileId, episodes.Select(e => I(e, "id")!.Value).ToList(), folder, rel));
    }

    // ---- Title (original language, rescan) -------------------------------------------------------

    /// <inheritdoc />
    public async Task<ArrTitleInfo?> FindTitleAsync(ArrTitleQuery query, CancellationToken ct = default)
    {
        try
        {
            return (await FindTitleNodeAsync(query, ct).ConfigureAwait(false)) is { } hit ? InfoOf(query.Service, hit) : null;
        }
        catch (ArrException e)
        {
            throw new ArrUnavailableException(e.Reason, e.Message);
        }
    }

    /// <inheritdoc />
    public async Task<bool> RescanTitleAsync(ArrTitleQuery query, CancellationToken ct = default)
    {
        try
        {
            if (await FindTitleNodeAsync(query, ct).ConfigureAwait(false) is not { } hit || I(hit, "id") is not { } id)
            {
                return false;
            }

            var command = query.Service == ArrServiceKind.Radarr
                ? new JsonObject { ["name"] = "RescanMovie", ["movieId"] = id }
                : new JsonObject { ["name"] = "RescanSeries", ["seriesId"] = id };
            await _api.PostAsync(query.Service, "command", command, ct).ConfigureAwait(false);
            return true;
        }
        catch (ArrException e)
        {
            _logger.LogInformation("{Service} rescan skipped: {Message}", query.Service, e.Message);
            return false;
        }
    }

    private static ArrTitleInfo InfoOf(ArrServiceKind service, JsonNode node)
        => new(service, I(node, "id")!.Value, S(node, "title"), node["originalLanguage"] is JsonObject lang ? S(lang, "name") : S(node, "originalLanguage"));

    private async Task<JsonNode?> FindTitleNodeAsync(ArrTitleQuery query, CancellationToken ct)
    {
        EnsureConfigured(query.Service);
        string? jellyfinPath = query.Path;
        if (jellyfinPath is not null)
        {
            _paths.Guard.Ensure(jellyfinPath);
        }

        if (query.Service == ArrServiceKind.Radarr)
        {
            string? arrFile = null;
            if (jellyfinPath is not null)
            {
                try
                {
                    arrFile = _paths.ToArr(ArrServiceKind.Radarr, jellyfinPath);
                }
                catch (ArrPathNotMappedException)
                {
                    // the provider ids may still match
                }
            }

            var movie = await FindMovieAsync(arrFile, query.TmdbId, query.ImdbId, ct).ConfigureAwait(false);
            return movie is not null && I(movie, "id") is not null ? movie : null;
        }

        try
        {
            var series = (await FindSeriesAsync(jellyfinPath, query.TvdbId, ct).ConfigureAwait(false))?.Series;
            return series is not null && I(series, "id") is not null ? series : null;
        }
        catch (ArrPathNotMappedException)
        {
            return null;
        }
    }

    // ---- Snapshot --------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<ArrSnapshot> SnapshotAsync(ArrTarget target, CancellationToken ct = default)
    {
        foreach (var p in target.Paths)
        {
            _paths.Guard.Ensure(p);
        }

        var now = _time.GetUtcNow();
        ArrSnapshot snap;
        try
        {
            snap = target.Service == ArrServiceKind.Radarr
                ? await SnapshotMovieAsync(target, now, ct).ConfigureAwait(false)
                : await SnapshotSeriesAsync(target, now, ct).ConfigureAwait(false);
        }
        catch (ArrException e)
        {
            return Skipped(target, now, e.Reason, e.Message);
        }
        catch (ArrPathNotMappedException e)
        {
            return Skipped(target, now, ArrSkipReason.PathNotMapped, e.Message);
        }

        if (!snap.Captured)
        {
            return snap;
        }

        var (tiers, tierMessage) = await LookupTiersAsync(target.Paths, ct).ConfigureAwait(false);
        return snap with { Tiers = tiers, TierSkipMessage = tierMessage };
    }

    private static ArrSnapshot Skipped(ArrTarget target, DateTimeOffset now, ArrSkipReason reason, string message)
        => new() { Captured = false, SkipReason = reason, SkipMessage = message, CreatedAt = now, Target = target };

    private async Task<ArrSnapshot> SnapshotMovieAsync(ArrTarget target, DateTimeOffset now, CancellationToken ct)
    {
        EnsureConfigured(ArrServiceKind.Radarr);
        var hit = await ResolveMovieAsync(target.Paths.FirstOrDefault(), target.TmdbId, target.ImdbId, ct).ConfigureAwait(false);
        if (hit is null)
        {
            return Skipped(target, now, ArrSkipReason.NotInArr, "Radarr has no movie for this file.");
        }

        var m = hit.Movie;
        return new ArrSnapshot
        {
            Captured = true,
            CreatedAt = now,
            Target = target,
            Movie = new ArrMovieSnapshot(
                hit.Resolved.MovieId!.Value,
                I(m, "tmdbId"),
                S(m, "imdbId"),
                S(m, "title"),
                B(m, "monitored"),
                I(m, "qualityProfileId"),
                hit.Resolved.ArrPath,
                hit.File is null ? null : FileInfo(hit.File)),
        };
    }

    private async Task<ArrSnapshot> SnapshotSeriesAsync(ArrTarget target, DateTimeOffset now, CancellationToken ct)
    {
        EnsureConfigured(ArrServiceKind.Sonarr);
        var found = await FindSeriesAsync(target.Paths.FirstOrDefault(), target.TvdbId, ct).ConfigureAwait(false);
        if (found is null)
        {
            return Skipped(target, now, ArrSkipReason.NotInArr, "Sonarr has no series for these files.");
        }

        var (series, folder) = found.Value;
        var seriesId = I(series, "id")!.Value;
        var episodes = new Dictionary<int, ArrEpisodeSnapshot>();
        var files = new Dictionary<int, ArrFileInfo>();
        foreach (var path in target.Paths)
        {
            var other = await FindSeriesAsync(path, null, ct).ConfigureAwait(false);
            if (other is not null && I(other.Value.Series, "id") != seriesId)
            {
                return Skipped(target, now, ArrSkipReason.Ambiguous, "The files belong to more than one Sonarr series.");
            }

            var hit = await MatchFileAsync(series, folder, path, ct).ConfigureAwait(false);
            if (hit is null)
            {
                continue;
            }

            files[hit.Resolved.FileId!.Value] = FileInfo(hit.File);
            foreach (var e in hit.Episodes)
            {
                episodes[I(e, "id")!.Value] = EpisodeOf(e);
            }
        }

        if (target.Episodes.Count > 0)
        {
            var all = await _api.GetAsync(ArrServiceKind.Sonarr, $"episode?seriesId={seriesId}", ct).ConfigureAwait(false) as JsonArray;
            foreach (var e in all ?? [])
            {
                if (e is not null && target.Episodes.Contains(new ArrEpisodeRef(I(e, "seasonNumber") ?? -1, I(e, "episodeNumber") ?? -1)))
                {
                    episodes[I(e, "id")!.Value] = EpisodeOf(e);
                }
            }
        }

        if (episodes.Count == 0)
        {
            return Skipped(target, now, ArrSkipReason.NotInArr, "Sonarr has no episode for these files.");
        }

        return new ArrSnapshot
        {
            Captured = true,
            CreatedAt = now,
            Target = target,
            Series = new ArrSeriesSnapshot(
                seriesId,
                I(series, "tvdbId"),
                S(series, "title"),
                folder,
                B(series, "monitored"),
                episodes.Values.OrderBy(e => e.Season).ThenBy(e => e.Episode).ToList(),
                files.Values.OrderBy(f => f.FileId).ToList()),
        };
    }

    private static ArrEpisodeSnapshot EpisodeOf(JsonNode e)
    {
        var fileId = I(e, "episodeFileId");
        return new ArrEpisodeSnapshot(I(e, "id")!.Value, I(e, "seasonNumber") ?? 0, I(e, "episodeNumber") ?? 0, B(e, "monitored"), fileId is > 0 ? fileId : null);
    }

    private static ArrFileInfo FileInfo(JsonNode f)
        => new(
            I(f, "id") ?? 0,
            S(f, "relativePath"),
            f["quality"]?["quality"]?["name"]?.GetValue<string>(),
            (f["customFormats"] as JsonArray)?.Select(c => S(c, "name")).OfType<string>().ToList() ?? [],
            I(f, "customFormatScore"),
            f["size"]?.GetValue<long>(),
            S(f, "sceneName"));

    private async Task<(IReadOnlyList<ArrTier> Tiers, string? Message)> LookupTiersAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (!_options.IncludeReleasesTier)
        {
            return ([], "arr-releases lookup disabled.");
        }

        var c = _connections.GetReleasesConnection();
        if (c is null || !c.IsConfigured)
        {
            return ([], "arr-releases is not configured.");
        }

        try
        {
            var body = new JsonObject { ["paths"] = new JsonArray(paths.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()) };
            var res = await _api.PostReleasesAsync(c, "lookup", body, ct).ConfigureAwait(false);
            var items = (res?["items"] as JsonArray)?.Where(i => i is not null).Select(i => i!).ToList() ?? [];
            var tiers = items.Select(i => new ArrTier(
                S(i, "path") ?? string.Empty,
                Str(i, "tier"),
                S(i, "tierLabel"),
                Str(i, "effectiveTier"),
                S(i, "effectiveLabel"),
                S(i, "app"),
                I(i, "id"),
                JsonSerializer.Deserialize<JsonElement>(i.ToJsonString()))).ToList();
            return (tiers, tiers.Count == 0 ? "arr-releases knows none of these files." : null);
        }
        catch (ArrException e)
        {
            _logger.LogInformation("arr-releases tier skipped: {Message}", e.Message);
            return ([], e.Message);
        }
    }

    // ---- Unmonitor -------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<ArrOperationResult> UnmonitorAsync(ArrSnapshot snapshot, CancellationToken ct = default)
    {
        if (!snapshot.Captured)
        {
            return NoSnapshot(snapshot);
        }

        try
        {
            if (snapshot.Movie is { } movie)
            {
                await SetMoviesMonitoredAsync(movie.MovieId, false, ct).ConfigureAwait(false);
            }
            else if (snapshot.Series is { } series)
            {
                // Only the archived episode ids; the series' own monitored flag is never touched.
                await SetEpisodesMonitoredAsync(series.Episodes.Select(e => e.EpisodeId).ToList(), false, ct).ConfigureAwait(false);
            }
        }
        catch (ArrException e)
        {
            return new ArrOperationResult(ArrOutcome.Skipped, e.Reason, e.Message, false, null, [], snapshot);
        }

        return new ArrOperationResult(ArrOutcome.Done, null, null, false, null, [], snapshot with { Unmonitored = true });
    }

    /// <inheritdoc />
    public async Task<ArrOperationResult> PruneAsync(ArrSnapshot snapshot, bool deleteFiles, CancellationToken ct = default)
    {
        if (!snapshot.Captured)
        {
            return NoSnapshot(snapshot);
        }

        try
        {
            if (snapshot.Movie is { } movie)
            {
                await SetMoviesMonitoredAsync(movie.MovieId, false, ct).ConfigureAwait(false);
                if (deleteFiles && movie.File is { } file)
                {
                    await _api.DeleteAsync(ArrServiceKind.Radarr, $"moviefile/{file.FileId}", ct).ConfigureAwait(false);
                }
            }
            else if (snapshot.Series is { } series)
            {
                await SetEpisodesMonitoredAsync(series.Episodes.Select(e => e.EpisodeId).ToList(), false, ct).ConfigureAwait(false);
                if (deleteFiles)
                {
                    foreach (var file in series.Files)
                    {
                        await _api.DeleteAsync(ArrServiceKind.Sonarr, $"episodefile/{file.FileId}", ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (ArrException e)
        {
            return new ArrOperationResult(ArrOutcome.Skipped, e.Reason, e.Message, false, null, [], snapshot);
        }

        return new ArrOperationResult(ArrOutcome.Done, null, null, false, null, [], snapshot with { Unmonitored = true });
    }

    private static ArrOperationResult NoSnapshot(ArrSnapshot snapshot)
        => new(ArrOutcome.Skipped, ArrSkipReason.NoSnapshot, "The snapshot was skipped; call SnapshotAsync(snapshot.Target) again.", false, null, [], snapshot);

    private Task SetMoviesMonitoredAsync(int movieId, bool monitored, CancellationToken ct)
        => _api.PutAsync(ArrServiceKind.Radarr, "movie/editor", new JsonObject { ["movieIds"] = new JsonArray(movieId), ["monitored"] = monitored }, ct);

    private async Task SetEpisodesMonitoredAsync(IReadOnlyCollection<int> ids, bool monitored, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return;
        }

        var arr = new JsonArray();
        foreach (var id in ids)
        {
            arr.Add(id);
        }

        await _api.PutAsync(ArrServiceKind.Sonarr, "episode/monitor", new JsonObject { ["episodeIds"] = arr, ["monitored"] = monitored }, ct).ConfigureAwait(false);
    }

    // ---- Restore ---------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<ArrOperationResult> RestoreAsync(ArrSnapshot snapshot, CancellationToken ct = default)
    {
        if (!snapshot.Captured)
        {
            return NoSnapshot(snapshot);
        }

        var problems = new List<string>();
        try
        {
            if (snapshot.Movie is { } movie)
            {
                await SetMoviesMonitoredAsync(movie.MovieId, movie.Monitored, ct).ConfigureAwait(false);
                var cmd = await _api.PostAsync(ArrServiceKind.Radarr, "command", new JsonObject { ["name"] = "RescanMovie", ["movieId"] = movie.MovieId }, ct).ConfigureAwait(false);
                var verified = await WaitAsync(ArrServiceKind.Radarr, cmd, problems, ct).ConfigureAwait(false);
                if (verified)
                {
                    verified = await VerifyMovieAsync(movie, problems, ct).ConfigureAwait(false);
                }

                return Restored(snapshot, _options.WaitForRescan ? verified : null, problems);
            }

            if (snapshot.Series is { } series)
            {
                await SetEpisodesMonitoredAsync(series.Episodes.Where(e => e.Monitored).Select(e => e.EpisodeId).ToList(), true, ct).ConfigureAwait(false);
                await SetEpisodesMonitoredAsync(series.Episodes.Where(e => !e.Monitored).Select(e => e.EpisodeId).ToList(), false, ct).ConfigureAwait(false);
                var cmd = await _api.PostAsync(ArrServiceKind.Sonarr, "command", new JsonObject { ["name"] = "RescanSeries", ["seriesId"] = series.SeriesId }, ct).ConfigureAwait(false);
                var verified = await WaitAsync(ArrServiceKind.Sonarr, cmd, problems, ct).ConfigureAwait(false);
                if (verified)
                {
                    verified = await VerifySeriesAsync(series, problems, ct).ConfigureAwait(false);
                }

                return Restored(snapshot, _options.WaitForRescan ? verified : null, problems);
            }
        }
        catch (ArrException e)
        {
            return new ArrOperationResult(ArrOutcome.Skipped, e.Reason, e.Message, false, null, problems, snapshot);
        }

        return NoSnapshot(snapshot);
    }

    private static ArrOperationResult Restored(ArrSnapshot snapshot, bool? verified, List<string> problems)
        => new(ArrOutcome.Done, null, null, true, verified, problems, snapshot with { Unmonitored = false });

    /// <summary>True when the command finished OK (or waiting is off, which returns true so verification is skipped by the caller).</summary>
    private async Task<bool> WaitAsync(ArrServiceKind kind, JsonNode? command, List<string> problems, CancellationToken ct)
    {
        if (!_options.WaitForRescan)
        {
            return false;
        }

        var id = command is null ? null : I(command, "id");
        if (id is null)
        {
            problems.Add("The rescan command returned no id.");
            return false;
        }

        var deadline = _time.GetUtcNow() + _options.RescanTimeout;
        while (true)
        {
            var status = (S(await _api.GetAsync(kind, $"command/{id}", ct).ConfigureAwait(false), "status") ?? string.Empty).ToLowerInvariant();
            if (status == "completed")
            {
                return true;
            }

            if (status is "failed" or "aborted" or "cancelled" or "orphaned")
            {
                problems.Add($"Rescan {status}.");
                return false;
            }

            if (_time.GetUtcNow() >= deadline)
            {
                problems.Add("Rescan did not finish in time.");
                return false;
            }

            await Task.Delay(_options.PollInterval, _time, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> VerifyMovieAsync(ArrMovieSnapshot movie, List<string> problems, CancellationToken ct)
    {
        if (await _api.GetAsync(ArrServiceKind.Radarr, $"movie/{movie.MovieId}", ct).ConfigureAwait(false) is not { } m)
        {
            problems.Add($"Movie {movie.MovieId} no longer exists in Radarr.");
            return false;
        }

        if (!B(m, "hasFile"))
        {
            problems.Add("The movie file was not re-imported.");
            return false;
        }

        if (B(m, "monitored") != movie.Monitored)
        {
            await SetMoviesMonitoredAsync(movie.MovieId, movie.Monitored, ct).ConfigureAwait(false);
        }

        return true;
    }

    private async Task<bool> VerifySeriesAsync(ArrSeriesSnapshot series, List<string> problems, CancellationToken ct)
    {
        var eps = (await _api.GetAsync(ArrServiceKind.Sonarr, $"episode?seriesId={series.SeriesId}", ct).ConfigureAwait(false) as JsonArray)
            ?.Where(e => e is not null).ToDictionary(e => I(e!, "id")!.Value, e => e!) ?? [];
        var drift = new List<ArrEpisodeSnapshot>();
        foreach (var e in series.Episodes.Where(e => e.EpisodeFileId is not null))
        {
            if (!eps.TryGetValue(e.EpisodeId, out var now))
            {
                problems.Add($"Episode {e.EpisodeId} (S{e.Season:00}E{e.Episode:00}) is missing: its id changed.");
            }
            else if ((I(now, "episodeFileId") ?? 0) <= 0)
            {
                problems.Add($"Episode {e.EpisodeId} (S{e.Season:00}E{e.Episode:00}) has no file after the rescan.");
            }
            else if (B(now, "monitored") != e.Monitored)
            {
                drift.Add(e);
            }
        }

        foreach (var g in drift.GroupBy(e => e.Monitored))
        {
            await SetEpisodesMonitoredAsync(g.Select(e => e.EpisodeId).ToList(), g.Key, ct).ConfigureAwait(false);
        }

        return problems.Count == 0;
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private void EnsureConfigured(ArrServiceKind kind)
    {
        if (!_connections.GetConnection(kind).IsConfigured)
        {
            throw new ArrException(ArrSkipReason.Unconfigured, kind + " URL and API key are not configured.");
        }
    }

    private static bool InFolder(string file, string? folder)
    {
        if (string.IsNullOrEmpty(folder))
        {
            return false;
        }

        var f = ArrPathMapper.Normalize(folder);
        return file.StartsWith(f + "/", StringComparison.Ordinal);
    }

    private static string Relative(string file, string folder)
        => file.StartsWith(folder + "/", StringComparison.Ordinal) ? file[(folder.Length + 1)..] : file;

    private static string? S(JsonNode? n, string name) => n?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string? Str(JsonNode? n, string name) => n?[name] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) : null;

    private static int? I(JsonNode? n, string name) => n?[name] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static bool B(JsonNode? n, string name) => n?[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
