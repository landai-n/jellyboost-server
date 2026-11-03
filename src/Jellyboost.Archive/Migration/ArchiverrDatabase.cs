using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Jellyboost.Archive.Migration;

/// <summary>A row of <c>archive_index</c>: what Archiverr believes is on the archive disk.</summary>
/// <param name="Item">The key: <c>category/name</c> or <c>category/name/season</c>.</param>
/// <param name="Parent">The series key for a season row, else null.</param>
/// <param name="ArchivedAt">When it was archived (ISO text).</param>
/// <param name="Bytes">The recorded size, usually null.</param>
public sealed record ArchiverrIndexRow(string Item, string? Parent, string? ArchivedAt, long? Bytes);

/// <summary>What <c>item_meta.json</c> holds about a title (title, overview, ratings, provider ids). All optional.</summary>
public sealed class ArchiverrMeta
{
    /// <summary>Gets or sets the title.</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the year.</summary>
    public int? Year { get; set; }

    /// <summary>Gets or sets the overview.</summary>
    public string? Overview { get; set; }

    /// <summary>Gets or sets the genres.</summary>
    public List<string> Genres { get; set; } = [];

    /// <summary>Gets or sets the community rating.</summary>
    public double? Rating { get; set; }

    /// <summary>Gets or sets the official rating (certification).</summary>
    public string? OfficialRating { get; set; }

    /// <summary>Gets or sets the runtime in minutes.</summary>
    public int? RuntimeMinutes { get; set; }

    /// <summary>Gets or sets the original title.</summary>
    public string? OriginalTitle { get; set; }

    /// <summary>Gets or sets the premiere date.</summary>
    public DateTime? PremiereDate { get; set; }

    /// <summary>Gets or sets when the title was added to Jellyfin.</summary>
    public DateTime? DateCreated { get; set; }

    /// <summary>Gets or sets the tagline.</summary>
    public string? Tagline { get; set; }

    /// <summary>Gets or sets the studios.</summary>
    public List<string> Studios { get; set; } = [];

    /// <summary>Gets or sets the provider ids (<c>Tmdb</c>, <c>Imdb</c>, <c>Tvdb</c>...).</summary>
    public Dictionary<string, string> ProviderIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets the names of the users who favorited it without having watched it.</summary>
    public List<string> FavoriteUsers { get; set; } = [];

    /// <summary>Gets or sets where the metadata came from (<c>jellyfin</c>, <c>lookup</c>, <c>filename</c>).</summary>
    public string? Source { get; set; }
}

/// <summary>Everything the migration reads from <c>archiverr.db</c>.</summary>
public sealed class ArchiverrData
{
    /// <summary>Gets the items Archiverr archived itself (never legacy nested), by key.</summary>
    public HashSet<string> ArchivedItems { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets the archive index.</summary>
    public List<ArchiverrIndexRow> Index { get; } = [];

    /// <summary>Gets the stored metadata by item key.</summary>
    public Dictionary<string, ArchiverrMeta> Meta { get; } = new(StringComparer.Ordinal);
}

/// <summary>Reads <c>archiverr.db</c> (read-only; it is never changed).</summary>
public static class ArchiverrDatabase
{
    /// <summary>Reads the three tables the migration needs.</summary>
    /// <param name="path">The database file.</param>
    /// <returns>The data.</returns>
    public static ArchiverrData Read(string path)
    {
        var data = new ArchiverrData();
        var tmp = (string?)null;
        try
        {
            SqliteConnection Open(string file)
            {
                var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                c.Open();
                return c;
            }

            SqliteConnection conn;
            try
            {
                conn = Open(path);
                using var probe = conn.CreateCommand();
                probe.CommandText = "SELECT COUNT(*) FROM sqlite_master";
                _ = probe.ExecuteScalar();
            }
            catch (SqliteException)
            {
                // a WAL database on a read-only mount cannot be opened in place: read a private copy
                tmp = Path.Combine(Path.GetTempPath(), "archiverr-" + Guid.NewGuid().ToString("N") + ".db");
                File.Copy(path, tmp);
                foreach (var ext in new[] { "-wal", "-shm" })
                {
                    if (File.Exists(path + ext))
                    {
                        File.Copy(path + ext, tmp + ext);
                    }
                }

                conn = Open(tmp);
            }

            using (conn)
            {
                foreach (var r in Query(conn, "SELECT item FROM archived_items"))
                {
                    data.ArchivedItems.Add(r.GetString(0));
                }

                foreach (var r in Query(conn, "SELECT item, parent, archived_at, bytes FROM archive_index ORDER BY item"))
                {
                    data.Index.Add(new ArchiverrIndexRow(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetInt64(3)));
                }

                foreach (var r in Query(conn, "SELECT item, json FROM item_meta"))
                {
                    data.Meta[r.GetString(0)] = ParseMeta(r.GetString(1));
                }
            }
        }
        finally
        {
            if (tmp is not null)
            {
                SqliteConnection.ClearAllPools();
                foreach (var f in new[] { tmp, tmp + "-wal", tmp + "-shm" })
                {
                    try
                    {
                        File.Delete(f);
                    }
                    catch (IOException)
                    {
                    }
                }
            }
        }

        return data;
    }

    /// <summary>Parses the <c>json</c> column of <c>item_meta</c>; unreadable JSON gives empty metadata.</summary>
    /// <param name="json">The JSON.</param>
    /// <returns>The metadata.</returns>
    public static ArchiverrMeta ParseMeta(string json)
    {
        var meta = new ArchiverrMeta();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            meta.Title = Str(root, "title");
            meta.Year = Int(root, "year");
            meta.Overview = Str(root, "overview");
            meta.Rating = root.TryGetProperty("rating", out var rt) && rt.ValueKind == JsonValueKind.Number ? rt.GetDouble() : null;
            meta.OfficialRating = Str(root, "officialRating");
            meta.RuntimeMinutes = Int(root, "runtimeMinutes");
            meta.Genres = Strings(root, "genres");
            if (root.TryGetProperty("favorites", out var fav) && fav.ValueKind == JsonValueKind.Object)
            {
                meta.FavoriteUsers = Strings(fav, "users");
            }

            JsonElement nfo = default;
            if (root.TryGetProperty("nfo", out var n) && n.ValueKind == JsonValueKind.Object)
            {
                nfo = n;
            }
            else if (root.TryGetProperty("providerIds", out var legacy) && legacy.ValueKind == JsonValueKind.Object)
            {
                AddIds(meta, legacy);
            }

            if (nfo.ValueKind == JsonValueKind.Object)
            {
                meta.OriginalTitle = Str(nfo, "originalTitle");
                meta.PremiereDate = Date(nfo, "premiereDate");
                meta.DateCreated = Date(nfo, "dateCreated");
                meta.Tagline = Str(nfo, "tagline");
                meta.Studios = Strings(nfo, "studios");
                if (nfo.TryGetProperty("providerIds", out var ids) && ids.ValueKind == JsonValueKind.Object)
                {
                    AddIds(meta, ids);
                }
            }
        }
        catch (JsonException)
        {
            // a corrupt row carries no metadata
        }

        return meta;
    }

    private static void AddIds(ArchiverrMeta meta, JsonElement ids)
    {
        foreach (var p in ids.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString()))
            {
                meta.ProviderIds[p.Name] = p.Value.GetString()!;
            }
        }
    }

    private static IEnumerable<SqliteDataReader> Query(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            yield return reader;
        }
    }

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;

    private static int? Int(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static DateTime? Date(JsonElement e, string name)
        => Str(e, name) is { } s && DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static List<string> Strings(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString())).Select(x => x.GetString()!).ToList()
            : [];
}
