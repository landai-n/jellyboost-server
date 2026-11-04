using System.Collections.Concurrent;
using System.Diagnostics;
using Jellyboost.Abstractions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Archive;

/// <summary>What one warm-up did (for the log line, the admin overview and tests).</summary>
/// <param name="ItemId">The title that was warmed up.</param>
/// <param name="Path">The file that was served.</param>
/// <param name="Archived">Whether the file was on LTS.</param>
/// <param name="Cancelled">Whether the warm-up was cancelled before it finished.</param>
/// <param name="Probed">Whether the media info had to be probed.</param>
/// <param name="HeadBytes">Bytes of the file start read (STS page cache).</param>
/// <param name="SubtitleStreams">Embedded subtitle streams handed to the extractor.</param>
/// <param name="Total">The wall time.</param>
public sealed record PrerollWarmupResult(Guid ItemId, string Path, bool Archived, bool Cancelled, bool Probed, long HeadBytes, int SubtitleStreams, TimeSpan Total);

/// <summary>
/// Uses the seconds of an intro (pre-roll, e.g. the Local Intros plugin) to warm up the title that plays behind it.
/// </summary>
/// <remarks>
/// <para><b>Signal.</b> <c>GET /Items/{id}/Intros</c> with a non-empty answer. Every client asks for the intros before it starts
/// the intro and before it asks for PlaybackInfo of the title, so this is the earliest reliable moment, it is independent of the
/// client and the intro provider, and it carries the intro ids. The hook is one line in <c>UserLibraryController</c>
/// (<see cref="ArchiveGate.NotifyIntrosServed"/>); the work runs in the background and never delays the response.</para>
/// <para><b>Archive rule.</b> LTS is only woken by playback-driven access. An intros request is the playback intent of that title
/// (the client is about to play it), so it may do what the start of playback does: the prewarm read of the file start
/// (<see cref="ArchiveTriggers.PrewarmAsync"/>, which honours <c>PrewarmMB</c> and its debounce). Nothing else touches an archived
/// file: no probe, no subtitle extraction (a whole-file read), no page-cache read.</para>
/// <para><b>STS.</b> The media info is probed when missing (the probe PlaybackInfo would do), embedded text subtitles are
/// extracted into the subtitle cache with <see cref="ISubtitleEncoder.ExtractAllExtractableSubtitles"/> (the call the subtitles
/// endpoint makes, same cache keys, same per-file locks, so a request that arrives meanwhile simply waits for it), and the first
/// <c>PrerollStsHeadMB</c> of the file are read to fill the page cache.</para>
/// <para><b>Lifetime.</b> One warm-up per user and item within <see cref="ArchiveOptions.PrerollDebounce"/>, at most
/// <see cref="ArchiveOptions.PrerollMaxParallel"/> at a time, each bounded by <see cref="ArchiveOptions.PrerollMaxDuration"/>.
/// It is cancelled when that user starts playing anything that is neither the title nor one of its intros, or stops an intro
/// early.</para>
/// </remarks>
public sealed class PrerollWarmup : IHostedService, IPrerollActivity, IDisposable
{
    private readonly ISessionManager _sessions;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSources;
    private readonly ISubtitleEncoder _subtitleEncoder;
    private readonly ArchiveInventory _inventory;
    private readonly ArchiveTriggers _triggers;
    private readonly ArchiveOptions _options;
    private readonly ILogger<PrerollWarmup> _logger;
    private readonly ConcurrentDictionary<(Guid User, Guid Item), Entry> _entries = new();
    private readonly ConcurrentQueue<PrerollWarmupResult> _results = new();
    private SemaphoreSlim _slots;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrerollWarmup"/> class.
    /// </summary>
    /// <param name="sessions">The session manager.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="mediaSources">The media source manager.</param>
    /// <param name="subtitleEncoder">The subtitle encoder.</param>
    /// <param name="inventory">The inventory.</param>
    /// <param name="triggers">The archive triggers (prewarm of archived files).</param>
    /// <param name="options">The options.</param>
    /// <param name="logger">The logger.</param>
    public PrerollWarmup(
        ISessionManager sessions,
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSources,
        ISubtitleEncoder subtitleEncoder,
        ArchiveInventory inventory,
        ArchiveTriggers triggers,
        ArchiveOptions options,
        ILogger<PrerollWarmup> logger)
    {
        _sessions = sessions;
        _libraryManager = libraryManager;
        _mediaSources = mediaSources;
        _subtitleEncoder = subtitleEncoder;
        _inventory = inventory;
        _triggers = triggers;
        _options = options;
        _logger = logger;
        _slots = new SemaphoreSlim(Math.Max(1, options.PrerollMaxParallel));
    }

    /// <summary>Gets the finished warm-ups, oldest first (last 200).</summary>
    public IReadOnlyList<PrerollWarmupResult> Results => _results.ToArray();

    /// <summary>Gets the number of warm-ups that were started and have not finished.</summary>
    public int Active => _entries.Values.Count(e => !e.Done);

    /// <inheritdoc />
    public void Dispose() => _slots.Dispose();

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart += OnPlaybackStart;
        _sessions.PlaybackStopped += OnPlaybackStopped;
        ArchiveGate.Preroll = this;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart -= OnPlaybackStart;
        _sessions.PlaybackStopped -= OnPlaybackStopped;
        if (ReferenceEquals(ArchiveGate.Preroll, this))
        {
            ArchiveGate.Preroll = null;
        }

        foreach (var entry in _entries.Values)
        {
            entry.Cancel();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void OnIntrosServed(Guid itemId, Guid userId, IReadOnlyList<Guid> introIds)
    {
        if (!_options.PrerollWarmupEnabled || introIds.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var key = (userId, itemId);
        var entry = new Entry(now, introIds.ToHashSet());
        while (true)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                if (now - existing.Started < _options.PrerollDebounce)
                {
                    return; // the same request again (a client retry, a second tab): one warm-up
                }

                if (!_entries.TryUpdate(key, entry, existing))
                {
                    continue;
                }

                existing.Cancel();
            }
            else if (!_entries.TryAdd(key, entry))
            {
                continue;
            }

            break;
        }

        // forget old entries so the dictionary stays small
        foreach (var old in _entries.Where(kv => now - kv.Value.Started > _options.PrerollDebounce * 5 && kv.Value.Done).Select(kv => kv.Key).ToList())
        {
            _entries.TryRemove(old, out _);
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(entry.Cancelled);
        cts.CancelAfter(_options.PrerollMaxDuration);
        _ = Task.Run(() => RunAsync(itemId, userId, entry, cts));
    }

    private async Task RunAsync(Guid itemId, Guid userId, Entry entry, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var total = Stopwatch.StartNew();
        string path = string.Empty;
        var archived = false;
        var probed = false;
        long head = 0;
        var subtitles = 0;
        var cancelled = false;
        string timings = string.Empty;
        var slotTaken = false;
        try
        {
            await _slots.WaitAsync(ct).ConfigureAwait(false);
            slotTaken = true;
            var queued = total.Elapsed;

            if (_libraryManager.GetItemById(itemId) is not Video { IsFileProtocol: true } video || string.IsNullOrEmpty(video.Path))
            {
                return;
            }

            path = video.Path;
            var row = _inventory.IsEnabled ? _inventory.GetByItem(video.Id) : null;
            archived = row is { ServedFromLts: true };

            if (archived)
            {
                // Playback intent: do what the start of playback does for an archived file and nothing more.
                var sw = Stopwatch.StartNew();
                await _triggers.PrewarmAsync(itemId, userId).ConfigureAwait(false);
                timings = $"lts-prewarm {sw.ElapsedMilliseconds} ms";
                return;
            }

            // the same sources PlaybackInfo builds; this runs the probe when the streams are missing
            var step = Stopwatch.StartNew();
            var hadStreams = video.GetMediaSources(false).Any(s => s.MediaStreams.Any(m => m.Type == MediaBrowser.Model.Entities.MediaStreamType.Video));
            var sources = await _mediaSources.GetPlaybackMediaSources(video, null, true, false, ct).ConfigureAwait(false);
            probed = !hadStreams;
            var probeMs = step.ElapsedMilliseconds;
            var source = sources.FirstOrDefault();
            ct.ThrowIfCancellationRequested();

            var subtitleTask = Task.CompletedTask;
            var subtitleWatch = Stopwatch.StartNew();
            if (_options.PrerollExtractSubtitles && source is not null)
            {
                subtitles = source.MediaStreams.Count(s => s is { IsExtractableSubtitleStream: true, SupportsExternalStream: true, IsExternal: false });
                if (subtitles > 0)
                {
                    subtitleTask = _subtitleEncoder.ExtractAllExtractableSubtitles(source, ct);
                }
            }

            var headWatch = Stopwatch.StartNew();
            if (_options.PrerollStsHeadBytes > 0)
            {
                head = await ReadHeadAsync(source?.Path ?? video.Path, _options.PrerollStsHeadBytes, ct).ConfigureAwait(false);
            }

            var headMs = headWatch.ElapsedMilliseconds;
            await subtitleTask.ConfigureAwait(false);
            timings = $"queued {queued.TotalMilliseconds:0} ms, probe {probeMs} ms, head {headMs} ms, subtitles {(subtitles > 0 ? subtitleWatch.ElapsedMilliseconds + " ms" : "none")}";
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Pre-roll warm-up of {Item} failed", itemId);
        }
        finally
        {
            if (slotTaken)
            {
                _slots.Release();
            }

            entry.Done = true;
            cts.Dispose();
            entry.Dispose();
            var result = new PrerollWarmupResult(itemId, path, archived, cancelled, probed, head, subtitles, total.Elapsed);
            _results.Enqueue(result);
            while (_results.Count > 200)
            {
                _results.TryDequeue(out _);
            }

            if (path.Length > 0 || cancelled)
            {
                _logger.LogInformation(
                    "Pre-roll warm-up of {Path} ({Tier}){Cancelled}: {Timings}; {Head} KB read, {Streams} subtitle stream(s), probed {Probed}, total {Total} ms",
                    path,
                    archived ? "LTS" : "STS",
                    cancelled ? " cancelled" : string.Empty,
                    timings.Length > 0 ? timings : "-",
                    head / 1024,
                    subtitles,
                    probed,
                    (long)result.Total.TotalMilliseconds);
            }
        }
    }

    private static async Task<long> ReadHeadAsync(string path, long bytes, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[256 * 1024];
        long read = 0;
        while (read < bytes)
        {
            var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        return read;
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Item is not { } item || _entries.IsEmpty)
        {
            return;
        }

        foreach (var user in e.Users)
        {
            foreach (var (key, entry) in _entries)
            {
                // the title itself or one of its intros starting is what we prepared for; anything else means they changed their mind
                if (key.User == user.Id && !entry.Done && key.Item != item.Id && !entry.IntroIds.Contains(item.Id))
                {
                    entry.Cancel();
                }
            }
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Item is not { } item || _entries.IsEmpty)
        {
            return;
        }

        // an intro stopped before it was half way through, or the title itself stopped: the user is leaving
        var early = !e.PlayedToCompletion
            && e.PlaybackPositionTicks is { } pos
            && item.RunTimeTicks is { } runtime
            && runtime > 0
            && pos < runtime / 2;
        foreach (var user in e.Users)
        {
            foreach (var (key, entry) in _entries)
            {
                if (key.User != user.Id || entry.Done)
                {
                    continue;
                }

                if (key.Item == item.Id || (entry.IntroIds.Contains(item.Id) && early))
                {
                    entry.Cancel();
                }
            }
        }
    }

    private sealed class Entry : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public Entry(DateTime started, HashSet<Guid> introIds)
        {
            Started = started;
            IntroIds = introIds;
        }

        public DateTime Started { get; }

        public HashSet<Guid> IntroIds { get; }

        public volatile bool Done;

        public CancellationToken Cancelled => _cts.Token;

        public void Dispose() => _cts.Dispose();

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
