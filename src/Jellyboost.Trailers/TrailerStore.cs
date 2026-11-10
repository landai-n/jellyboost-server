using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using Jellyboost.Trailers.Configuration;

namespace Jellyboost.Trailers;

/// <summary>What is known of one trailer video of an item: whether it could be stored.</summary>
/// <param name="VideoId">The YouTube video.</param>
/// <param name="Stored">Whether the file was written (false: it failed or was skipped).</param>
/// <param name="At">When.</param>
/// <param name="Reason">Why it was not stored.</param>
public sealed record TrailerRecord(string VideoId, bool Stored, DateTime At, string? Reason = null);

/// <summary>
/// What is known of an item's trailers: for each reading language, its YouTube trailers best first (see
/// <see cref="TrailerRanking"/>), and the outcome of each video tried.
/// </summary>
/// <param name="Source"><see cref="FromTmdb"/> (ranked per language) or <see cref="FromItem"/> (the item's own list, every language).</param>
/// <param name="ChosenAt">When the choices were made.</param>
/// <param name="Choices">Language (<c>fr</c>) to video ids, best first; <see cref="FromItem"/> keeps one list under the empty key.</param>
/// <param name="Names">Video id to its title on TMDB.</param>
/// <param name="Videos">Video id to its outcome.</param>
public sealed record TrailerIndex(
    string Source,
    DateTime ChosenAt,
    IReadOnlyDictionary<string, string[]> Choices,
    IReadOnlyDictionary<string, string> Names,
    IReadOnlyDictionary<string, TrailerRecord> Videos)
{
    /// <summary>Choices ranked per language from TMDB's videos.</summary>
    public const string FromTmdb = "tmdb";

    /// <summary>The item's own trailer list, for every language (no TMDB id, or TMDB failed).</summary>
    public const string FromItem = "item";

    /// <summary>Gets an index with nothing chosen and nothing tried.</summary>
    public static TrailerIndex Empty { get; } = new(FromItem, DateTime.MinValue, new Dictionary<string, string[]>(), new Dictionary<string, string>(), new Dictionary<string, TrailerRecord>());

    /// <summary>The trailers someone reading <paramref name="language"/> gets, best first.</summary>
    /// <param name="language">The two-letter language.</param>
    /// <returns>The video ids.</returns>
    public IReadOnlyList<string> CandidatesFor(string language)
    {
        if (Source != FromTmdb)
        {
            return Choices.TryGetValue(string.Empty, out var all) ? all : [];
        }

        // a language picked since the choices were made: English until they are made again
        return Choices.TryGetValue(language, out var mine) ? mine
            : Choices.TryGetValue("en", out var en) ? en
            : Choices.Values.FirstOrDefault() ?? [];
    }
}

/// <summary>
/// The stored trailers: <c>{itemId}.{videoId}.mp4</c> beside <c>{itemId}.json</c> (a <see cref="TrailerIndex"/>) in one folder,
/// outside the media folders (read-only on staging, moved by the archive, owned by the *arr). An item keeps one file per language
/// read in the household, shared when two languages pick the same video.
/// </summary>
public class TrailerStore
{
    /// <summary>How many of a language's trailers are tried, in order, until one is stored.</summary>
    public const int MaxTries = 3;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private readonly IConfigurationManager _config;
    private readonly IServerApplicationPaths _paths;
    private readonly ConcurrentDictionary<Guid, TrailerIndex?> _cache = new();

    /// <summary>Initializes a new instance of the <see cref="TrailerStore"/> class.</summary>
    /// <param name="config">The server configuration.</param>
    /// <param name="paths">The server paths.</param>
    public TrailerStore(IConfigurationManager config, IServerApplicationPaths paths)
    {
        _config = config;
        _paths = paths;
    }

    /// <summary>Gets the settings, read now.</summary>
    public virtual TrailerSettings Settings
        => TrailerSettings.From(_config.GetConfiguration<JellyboostTrailersConfiguration>(JellyboostTrailersConfiguration.Key), _paths.DataPath);

    /// <summary>Gets the server's data folder.</summary>
    public string DataPath => _paths.DataPath;

    /// <summary>Gets how long TMDB's choices are kept before they are asked again.</summary>
    public static TimeSpan ChoicesLifetime { get; } = TimeSpan.FromDays(30);

    /// <summary>Gets how long the item's own list is used before TMDB is asked again (it failed, or the item had no TMDB id).</summary>
    public static TimeSpan FallbackLifetime { get; } = TimeSpan.FromDays(1);

    /// <summary>The stored file of one of an item's trailers.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="videoId">The YouTube video.</param>
    /// <returns>Its path.</returns>
    public string VideoPath(Guid itemId, string videoId) => Path.Combine(Settings.Directory, itemId.ToString("N") + "." + videoId + ".mp4");

    /// <summary>The trailer of an item for someone reading a language, when one is stored.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="language">The two-letter language.</param>
    /// <returns>Its path, or null.</returns>
    public string? Find(Guid itemId, string language)
        => Read(itemId) is { } index ? Current(itemId, index, language) : null;

    /// <summary>
    /// The file a language plays: its best trailer that is stored, passing over the ones that could not be had; null while a better
    /// one waits for its download (the client then plays it from YouTube).
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="index">Its index.</param>
    /// <param name="language">The two-letter language.</param>
    /// <returns>Its path, or null.</returns>
    public string? Current(Guid itemId, TrailerIndex index, string language)
    {
        foreach (var video in index.CandidatesFor(language))
        {
            var path = VideoPath(itemId, video);
            if (File.Exists(path))
            {
                return path;
            }

            if (!index.Videos.TryGetValue(video, out var r) || r.Stored)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>The first of some trailers that is stored.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="videoIds">The video ids, best first.</param>
    /// <returns>Its path, or null.</returns>
    public string? FirstStored(Guid itemId, IEnumerable<string> videoIds)
        => videoIds.Select(v => VideoPath(itemId, v)).FirstOrDefault(File.Exists);

    /// <summary>Reads what is known of an item's trailers (kept in memory; a record of the single-trailer store is converted).</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The index, or null.</returns>
    public TrailerIndex? Read(Guid itemId) => _cache.GetOrAdd(itemId, Load);

    /// <summary>Writes what is known of an item's trailers.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="index">The index.</param>
    public void Write(Guid itemId, TrailerIndex index)
    {
        Directory.CreateDirectory(Settings.Directory);
        var path = RecordPath(itemId);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(index, _json));
        File.Move(tmp, path, true);
        _cache[itemId] = index;
    }

    /// <summary>Records the outcome of one video of an item.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="record">The outcome.</param>
    public void Record(Guid itemId, TrailerRecord record)
    {
        var index = Read(itemId) ?? TrailerIndex.Empty;
        var videos = new Dictionary<string, TrailerRecord>(index.Videos, StringComparer.Ordinal) { [record.VideoId] = record };
        Write(itemId, index with { Videos = videos });
    }

    /// <summary>Whether one language of an item needs a download (see <see cref="ToFetch"/>).</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="index">Its index.</param>
    /// <param name="language">The language.</param>
    /// <param name="now">Now.</param>
    /// <returns>Whether to fetch.</returns>
    public bool LanguageNeeds(Guid itemId, TrailerIndex index, string language, DateTime now)
        => ToFetch(itemId, index, language, now).Count > 0;

    /// <summary>
    /// The videos to download, in order, for a language to play its best trailer: those ranked above its stored one (or all, when
    /// none is), never tried or failed long enough ago, among its first <see cref="MaxTries"/>.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="index">Its index.</param>
    /// <param name="language">The language.</param>
    /// <param name="now">Now.</param>
    /// <returns>The video ids.</returns>
    public IReadOnlyList<string> ToFetch(Guid itemId, TrailerIndex index, string language, DateTime now)
        => index.CandidatesFor(language).Take(MaxTries).TakeWhile(v => !File.Exists(VideoPath(itemId, v))).Where(v => Due(index, v, now)).ToList();

    /// <summary>Whether a video may be downloaded now: never tried, failed long enough ago, or stored but its file is gone.</summary>
    /// <param name="index">The item's index.</param>
    /// <param name="videoId">The video.</param>
    /// <param name="now">Now.</param>
    /// <returns>Whether.</returns>
    public bool Due(TrailerIndex index, string videoId, DateTime now)
        => !index.Videos.TryGetValue(videoId, out var r) || r.Stored || now - r.At >= Settings.Retry;

    /// <summary>Removes an item's stored files other than <paramref name="keep"/>.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="keep">The videos still played.</param>
    public void Prune(Guid itemId, IEnumerable<string> keep)
    {
        var kept = keep.Select(v => VideoPath(itemId, v)).ToHashSet(StringComparer.Ordinal);
        foreach (var file in FilesOf(itemId).Where(f => f.EndsWith(".mp4", StringComparison.Ordinal) && !kept.Contains(f)))
        {
            TryDelete(file);
        }
    }

    /// <summary>Removes an item's trailers and index.</summary>
    /// <param name="itemId">The item.</param>
    public void Delete(Guid itemId)
    {
        foreach (var file in FilesOf(itemId))
        {
            TryDelete(file);
        }

        _cache.TryRemove(itemId, out _);
    }

    /// <summary>The items that have something stored.</summary>
    /// <returns>Their ids.</returns>
    public IReadOnlyCollection<Guid> StoredIds()
    {
        var dir = Settings.Directory;
        if (!Directory.Exists(dir))
        {
            return Array.Empty<Guid>();
        }

        return Directory.EnumerateFiles(dir)
            .Select(f => Path.GetFileName(f).Split('.')[0])
            .Select(n => Guid.TryParseExact(n, "N", out var id) ? id : Guid.Empty)
            .Where(id => !id.Equals(Guid.Empty))
            .ToHashSet();
    }

    /// <summary>Counts what is stored.</summary>
    /// <returns>Files and bytes.</returns>
    public (int Files, long Bytes) Usage()
    {
        var dir = Settings.Directory;
        if (!Directory.Exists(dir))
        {
            return (0, 0);
        }

        var files = new DirectoryInfo(dir).EnumerateFiles("*.mp4").ToList();
        return (files.Count, files.Sum(f => f.Length));
    }

    /// <summary>A fresh scratch folder for one download, inside the trailers folder (same disk: the final move is a rename).</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The folder.</returns>
    public string ScratchFolder(Guid itemId)
    {
        var dir = Path.Combine(Settings.Directory, ".work", itemId.ToString("N"));
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, true);
        }

        Directory.CreateDirectory(dir);
        return dir;
    }

    private string RecordPath(Guid itemId) => Path.Combine(Settings.Directory, itemId.ToString("N") + ".json");

    private IEnumerable<string> FilesOf(Guid itemId)
    {
        var dir = Settings.Directory;
        return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, itemId.ToString("N") + ".*").ToList() : [];
    }

    private TrailerIndex? Load(Guid itemId)
    {
        try
        {
            var path = RecordPath(itemId);
            if (!File.Exists(path))
            {
                return null;
            }

            var text = File.ReadAllText(path);
            if (JsonNode.Parse(text) is JsonObject node && node.ContainsKey("videoId"))
            {
                return Upgrade(itemId, JsonSerializer.Deserialize<TrailerRecord>(text, _json));
            }

            return JsonSerializer.Deserialize<TrailerIndex>(text, _json);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // the single-trailer store kept {itemId}.mp4 and that video's record: the file is kept under its video, and the choices are
    // due, so a language whose best trailer it is does not download it again
    private TrailerIndex? Upgrade(Guid itemId, TrailerRecord? old)
    {
        if (old is null)
        {
            return null;
        }

        var legacy = Path.Combine(Settings.Directory, itemId.ToString("N") + ".mp4");
        if (File.Exists(legacy))
        {
            File.Move(legacy, VideoPath(itemId, old.VideoId), true);
        }

        var index = TrailerIndex.Empty with { Videos = new Dictionary<string, TrailerRecord>(StringComparer.Ordinal) { [old.VideoId] = old } };
        Write(itemId, index);
        return index;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // gone already, or the next sweep removes it
        }
    }
}
