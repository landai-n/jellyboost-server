using System.Collections.Concurrent;
using Jellyboost.Archive.Arr;
using Jellyboost.Data;
using Jellyboost.Data.Entities;
using Jellyboost.Releases.Tiers;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Releases;

/// <summary>Works out the tier of a file without arr-releases, from what the library database knows about its tracks.</summary>
public interface ILocalTierSource
{
    /// <summary>Measures a file. Reads the database only, never the file.</summary>
    /// <param name="file">The file (its STS path identifies it; an archive path is never used).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The tier as an arr-releases item (app radarr or sonarr, id 0), or null when the database knows no tracks of the file.</returns>
    Task<ReleasesItem?> MeasureAsync(ReleasesFile file, CancellationToken ct);
}

/// <summary>The original language of a title.</summary>
public interface ITitleLanguageSource
{
    /// <summary>Gets the original language of the title a file belongs to, as the arr spells it (for example French).</summary>
    /// <param name="file">The file.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The language; null when unknown (the arr does not know the title, says nothing, or cannot be reached).</returns>
    Task<string?> GetAsync(ReleasesFile file, CancellationToken ct);
}

/// <summary>How a library item is looked up in Radarr or Sonarr.</summary>
public static class ReleasesTitleQuery
{
    /// <summary>Builds the lookup of the title of a file: provider ids of the movie, or of the series of an episode, and the STS path.</summary>
    /// <param name="library">The library.</param>
    /// <param name="file">The file.</param>
    /// <returns>The app and the query; null when the item is gone or is not a movie or an episode.</returns>
    public static (string App, ArrTitleQuery Query)? For(ILibraryManager library, ReleasesFile file)
    {
        var item = library.GetItemById(file.ItemId);
        if (item is Episode episode)
        {
            var series = library.GetItemById(episode.SeriesId);
            int? tvdb = int.TryParse(series?.GetProviderId(MetadataProvider.Tvdb), out var t) ? t : null;
            return ("sonarr", new ArrTitleQuery(ArrServiceKind.Sonarr, null, null, tvdb, file.StsPath));
        }

        if (item is Video video)
        {
            int? tmdb = int.TryParse(video.GetProviderId(MetadataProvider.Tmdb), out var m) ? m : null;
            return ("radarr", new ArrTitleQuery(ArrServiceKind.Radarr, tmdb, video.GetProviderId(MetadataProvider.Imdb), null, file.StsPath));
        }

        return null;
    }

    /// <summary>Gets the key a title is cached under: app and provider id, or null when the title has no provider id.</summary>
    /// <param name="app">radarr or sonarr.</param>
    /// <param name="query">The lookup.</param>
    /// <returns>For example <c>radarr:tmdb:603</c>.</returns>
    public static string? KeyOf(string app, ArrTitleQuery query)
        => query.TmdbId is > 0 ? $"{app}:tmdb:{query.TmdbId}"
            : !string.IsNullOrEmpty(query.ImdbId) ? $"{app}:imdb:{query.ImdbId}"
            : query.TvdbId is > 0 ? $"{app}:tvdb:{query.TvdbId}"
            : null;
}

/// <summary>
/// The original language of a title from Radarr or Sonarr, asked once per title: kept in memory and in <c>jellyboost.db</c>
/// (<c>ReleasesTitleLanguages</c>). Jellyfin's own metadata does not carry the original language, so without the arr the
/// language is unknown. An answer is final; "unknown" is only remembered for a few minutes, so the arr is not asked for every
/// file of a series.
/// </summary>
public sealed class TitleLanguageCache : ITitleLanguageSource, IDisposable
{
    private static readonly TimeSpan UnknownFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UnreachableFor = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (string? Language, DateTime Until)> _memory = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _lookup = new(1, 1);
    private readonly ILibraryManager _library;
    private readonly JellyboostDatabase _database;
    private readonly IArrArchiveClient? _arr;
    private readonly ILogger<TitleLanguageCache> _logger;

    /// <summary>Initializes a new instance of the <see cref="TitleLanguageCache"/> class.</summary>
    /// <param name="library">The library.</param>
    /// <param name="database">The Jellyboost database.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="arr">The Radarr/Sonarr client, when registered.</param>
    public TitleLanguageCache(ILibraryManager library, JellyboostDatabase database, ILogger<TitleLanguageCache> logger, IArrArchiveClient? arr = null)
    {
        _library = library;
        _database = database;
        _logger = logger;
        _arr = arr;
    }

    /// <inheritdoc />
    public void Dispose() => _lookup.Dispose();

    /// <inheritdoc />
    public async Task<string?> GetAsync(ReleasesFile file, CancellationToken ct)
    {
        if (ReleasesTitleQuery.For(_library, file) is not { } title)
        {
            return null;
        }

        var (app, query) = title;

        var key = ReleasesTitleQuery.KeyOf(app, query) ?? $"{app}:path:{System.IO.Path.GetDirectoryName(file.StsPath)}";
        if (Remembered(key, out var known))
        {
            return known;
        }

        await _lookup.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Remembered(key, out known))
            {
                return known;
            }

            if (await ReadAsync(key, ct).ConfigureAwait(false) is { Length: > 0 } stored)
            {
                _memory[key] = (stored, DateTime.MaxValue);
                return stored;
            }

            if (_arr is null)
            {
                return null;
            }

            ArrTitleInfo? info;
            try
            {
                info = await _arr.FindTitleAsync(query, ct).ConfigureAwait(false);
            }
            catch (ArrUnavailableException e)
            {
                _logger.LogInformation("Original language of {Key} unknown: {Reason}", key, e.Message);
                _memory[key] = (null, DateTime.UtcNow + UnreachableFor);
                return null;
            }

            if (info?.OriginalLanguage is { Length: > 0 } language)
            {
                _memory[key] = (language, DateTime.MaxValue);
                if (!key.Contains(":path:", StringComparison.Ordinal))
                {
                    await WriteAsync(key, language, ct).ConfigureAwait(false);
                }

                return language;
            }

            _memory[key] = (null, DateTime.UtcNow + UnknownFor);
            return null;
        }
        finally
        {
            _lookup.Release();
        }
    }

    private bool Remembered(string key, out string? language)
    {
        if (_memory.TryGetValue(key, out var e) && e.Until > DateTime.UtcNow)
        {
            language = e.Language;
            return true;
        }

        language = null;
        return false;
    }

    private async Task<string?> ReadAsync(string key, CancellationToken ct)
    {
        if (key.Contains(":path:", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                return (await context.ReleasesTitleLanguages.AsNoTracking().FirstOrDefaultAsync(l => l.Key == key, ct).ConfigureAwait(false))?.Language;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Could not read the cached original language of {Key}", key);
            return null;
        }
    }

    private async Task WriteAsync(string key, string language, CancellationToken ct)
    {
        try
        {
            var context = _database.CreateContext();
            await using (context.ConfigureAwait(false))
            {
                var row = await context.ReleasesTitleLanguages.FirstOrDefaultAsync(l => l.Key == key, ct).ConfigureAwait(false);
                if (row is null)
                {
                    context.ReleasesTitleLanguages.Add(new ReleasesTitleLanguage { Key = key, Language = language, CheckedAt = DateTime.UtcNow });
                }
                else
                {
                    row.Language = language;
                    row.CheckedAt = DateTime.UtcNow;
                }

                await context.SaveChangesAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Could not cache the original language of {Key}", key);
        }
    }
}

/// <summary>
/// Measures a file from the audio and subtitle tracks Jellyfin stored in its database (never the file, which may be on the
/// archive disk), with the rules of arr-releases (<see cref="ReleaseTiers"/>).
/// </summary>
public sealed class LocalTierSource : ILocalTierSource
{
    private readonly ILibraryManager _library;
    private readonly IMediaStreamRepository _streams;
    private readonly ITitleLanguageSource _languages;

    /// <summary>Initializes a new instance of the <see cref="LocalTierSource"/> class.</summary>
    /// <param name="library">The library.</param>
    /// <param name="streams">The media stream repository (database).</param>
    /// <param name="languages">The original language source.</param>
    public LocalTierSource(ILibraryManager library, IMediaStreamRepository streams, ITitleLanguageSource languages)
    {
        _library = library;
        _streams = streams;
        _languages = languages;
    }

    /// <inheritdoc />
    public async Task<ReleasesItem?> MeasureAsync(ReleasesFile file, CancellationToken ct)
    {
        var item = _library.GetItemById(file.ItemId);
        if (item is not Video)
        {
            return null;
        }

        var streams = _streams.GetMediaStreams(new MediaStreamQuery { ItemId = item.Id }).ToList();
        if (!streams.Any(s => s.Type is MediaStreamType.Audio or MediaStreamType.Subtitle or MediaStreamType.Video))
        {
            return null; // never probed: nothing to measure
        }

        var tracks = new TierStreams(
            streams.Where(s => s.Type == MediaStreamType.Audio).Select(s => ReleaseTiers.StreamLang(s.Language, s.Title)).ToList(),
            streams.Where(s => s.Type == MediaStreamType.Subtitle).Select(s => ReleaseTiers.StreamLang(s.Language, s.Title)).ToList());
        var original = await _languages.GetAsync(file, ct).ConfigureAwait(false);
        var tier = ReleaseTiers.Measure(tracks, original);
        var dub = tier.FrAudio ? ReleaseTiers.DubYes : ReleaseTiers.DubUnknown;
        var episode = item as Episode;
        return new ReleasesItem
        {
            App = episode is null ? "radarr" : "sonarr",
            Id = 0,
            Title = episode is null ? item.Name : episode.Name,
            SeriesTitle = episode?.SeriesName,
            Season = episode?.ParentIndexNumber,
            Episode = episode?.IndexNumber,
            OriginalLanguage = original,
            Tier = tier.Value,
            EffectiveTier = ReleaseTiers.Effective(tier.Value, tier.Ladder, dub),
            Dub = new ReleasesDub { Status = dub },
        };
    }
}
