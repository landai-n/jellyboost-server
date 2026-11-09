using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using Jellyboost.Trailers.Configuration;

namespace Jellyboost.Trailers;

/// <summary>What is known of an item's trailer: the YouTube video it came from and whether it could be stored.</summary>
/// <param name="VideoId">The YouTube video.</param>
/// <param name="Stored">Whether the file was written (false: it failed or was skipped).</param>
/// <param name="At">When.</param>
/// <param name="Reason">Why it was not stored.</param>
public sealed record TrailerRecord(string VideoId, bool Stored, DateTime At, string? Reason = null);

/// <summary>
/// The stored trailers: <c>{itemId}.mp4</c> beside <c>{itemId}.json</c> (a <see cref="TrailerRecord"/>) in one folder, outside the
/// media folders (read-only on staging, moved by the archive, owned by the *arr).
/// </summary>
public class TrailerStore
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private readonly IConfigurationManager _config;
    private readonly IServerApplicationPaths _paths;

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

    /// <summary>The stored trailer of an item.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>Its path.</returns>
    public string VideoPath(Guid itemId) => Path.Combine(Settings.Directory, itemId.ToString("N") + ".mp4");

    /// <summary>The trailer of an item when there is one.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>Its path, or null.</returns>
    public string? Find(Guid itemId)
    {
        var path = VideoPath(itemId);
        return File.Exists(path) ? path : null;
    }

    /// <summary>Reads what is known of an item's trailer.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The record, or null.</returns>
    public TrailerRecord? Read(Guid itemId)
    {
        try
        {
            var path = RecordPath(itemId);
            return File.Exists(path) ? JsonSerializer.Deserialize<TrailerRecord>(File.ReadAllText(path), _json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Writes what is known of an item's trailer.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="record">The record.</param>
    public void Write(Guid itemId, TrailerRecord record)
    {
        Directory.CreateDirectory(Settings.Directory);
        var path = RecordPath(itemId);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(record, _json));
        File.Move(tmp, path, true);
    }

    /// <summary>
    /// Whether an item needs its trailer fetched: it has a YouTube trailer, and no stored file of that video, and no recent
    /// failure for it.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="videoId">Its first YouTube trailer.</param>
    /// <param name="now">Now.</param>
    /// <returns>Whether to fetch.</returns>
    public bool Needs(Guid itemId, string? videoId, DateTime now)
        => Needs(itemId, videoId is null ? Array.Empty<string>() : new[] { videoId }, now);

    /// <summary>
    /// Whether an item needs its trailer fetched: it has YouTube trailers, and neither a stored file of one of them nor a recent
    /// failure of them (a record of a video it no longer lists means its trailers changed).
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="videoIds">Its YouTube trailers.</param>
    /// <param name="now">Now.</param>
    /// <returns>Whether to fetch.</returns>
    public bool Needs(Guid itemId, IReadOnlyList<string> videoIds, DateTime now)
    {
        if (videoIds.Count == 0)
        {
            return false;
        }

        var record = Read(itemId);
        if (record is null || !videoIds.Contains(record.VideoId, StringComparer.Ordinal))
        {
            return true;
        }

        return record.Stored ? Find(itemId) is null : now - record.At >= Settings.Retry;
    }

    /// <summary>Removes an item's trailer and record.</summary>
    /// <param name="itemId">The item.</param>
    public void Delete(Guid itemId)
    {
        TryDelete(VideoPath(itemId));
        TryDelete(RecordPath(itemId));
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
            .Select(f => Path.GetFileNameWithoutExtension(f))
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
