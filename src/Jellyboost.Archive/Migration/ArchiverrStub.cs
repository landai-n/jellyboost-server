using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace Jellyboost.Archive.Migration;

/// <summary>A stub folder of Archiverr read from disk: its NFO, its artwork and its marker. Only STS is read.</summary>
public sealed class ArchiverrStub
{
    private static readonly Dictionary<string, string> ArtworkTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["poster"] = "Primary",
        ["fanart"] = "Backdrop",
        ["fanart1"] = "Backdrop",
        ["fanart2"] = "Backdrop",
        ["logo"] = "Logo",
        ["landscape"] = "Thumb",
        ["banner"] = "Banner",
        ["clearart"] = "Art",
        ["disc"] = "Disc",
    };

    /// <summary>Gets or sets the stub folder.</summary>
    public string Dir { get; set; } = string.Empty;

    /// <summary>Gets or sets the item key the folder's marker names (null when there is no marker).</summary>
    public string? MarkerItem { get; set; }

    /// <summary>Gets or sets the metadata read from the NFO.</summary>
    public ArchiverrMeta Nfo { get; set; } = new();

    /// <summary>Gets the artwork files: Jellyfin image type, index, file.</summary>
    public List<(string Type, int Index, string File)> Artwork { get; } = [];

    /// <summary>Gets or sets the <c>.strm</c> file of a movie stub (null for series).</summary>
    public string? StrmFile { get; set; }

    /// <summary>Gets or sets a value indicating whether the NFO asked for the metadata to be kept (<c>lockdata</c>).</summary>
    public bool Locked { get; set; }

    /// <summary>Reads a stub folder.</summary>
    /// <param name="dir">The folder.</param>
    /// <param name="series">True for a series stub (<c>tvshow.nfo</c>), false for a movie stub.</param>
    /// <returns>The stub, or null when the folder does not exist.</returns>
    public static ArchiverrStub? Read(string dir, bool series)
    {
        if (!Directory.Exists(dir))
        {
            return null;
        }

        var stub = new ArchiverrStub { Dir = dir };
        var markerPath = Path.Combine(dir, ArchiverrNaming.StubMarkerFile);
        if (File.Exists(markerPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(markerPath));
                stub.MarkerItem = doc.RootElement.TryGetProperty("item", out var i) ? i.GetString() : null;
            }
            catch (JsonException)
            {
            }
        }

        foreach (var file in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            var ext = Path.GetExtension(name);
            var stem = Path.GetFileNameWithoutExtension(name);
            if (ext.Equals(".nfo", StringComparison.OrdinalIgnoreCase) && (series ? stem.Equals("tvshow", StringComparison.OrdinalIgnoreCase) : !stem.Equals("tvshow", StringComparison.OrdinalIgnoreCase)))
            {
                ReadNfo(file, stub);
            }
            else if (ext.Equals(".strm", StringComparison.OrdinalIgnoreCase))
            {
                stub.StrmFile = file;
            }
            else if (ArtworkTypes.TryGetValue(stem, out var type) && ext.ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp")
            {
                var index = stem.StartsWith("fanart", StringComparison.OrdinalIgnoreCase) && stem.Length > 6 ? int.Parse(stem[6..], CultureInfo.InvariantCulture) : 0;
                stub.Artwork.Add((type, index, file));
            }
        }

        return stub;
    }

    /// <summary>Normalizes the name of a provider id (<c>tmdb</c> to <c>Tmdb</c>).</summary>
    /// <param name="key">The name.</param>
    /// <returns>The Jellyfin provider name.</returns>
    public static string NormalizeProvider(string key) => key.ToLowerInvariant() switch
    {
        "tmdb" => "Tmdb",
        "imdb" => "Imdb",
        "tvdb" => "Tvdb",
        "tmdbcollection" => "TmdbCollection",
        "tvrage" => "TvRage",
        "zap2it" => "Zap2It",
        var other when other.Length > 0 => char.ToUpperInvariant(other[0]) + other[1..],
        _ => key,
    };

    private static void ReadNfo(string file, ArchiverrStub stub)
    {
        try
        {
            var root = XDocument.Load(file).Root;
            if (root is null)
            {
                return;
            }

            string? Text(string n) => root.Element(n)?.Value is { Length: > 0 } v ? v.Trim() : null;
            var m = stub.Nfo;
            m.Title = Text("title");
            m.OriginalTitle = Text("originaltitle");
            m.Year = int.TryParse(Text("year"), CultureInfo.InvariantCulture, out var y) ? y : null;
            m.PremiereDate = DateTime.TryParse(Text("premiered"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var p) ? p : null;
            m.Overview = Text("plot");
            m.Tagline = Text("tagline");
            m.RuntimeMinutes = int.TryParse(Text("runtime"), CultureInfo.InvariantCulture, out var r) ? r : null;
            m.OfficialRating = Text("mpaa");
            m.Rating = double.TryParse(Text("rating"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rt) ? rt : null;
            m.Genres = root.Elements("genre").Select(e => e.Value.Trim()).Where(s => s.Length > 0).ToList();
            m.Studios = root.Elements("studio").Select(e => e.Value.Trim()).Where(s => s.Length > 0).ToList();
            m.DateCreated = DateTime.TryParse(Text("dateadded"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            stub.Locked = string.Equals(Text("lockdata"), "true", StringComparison.OrdinalIgnoreCase);
            foreach (var id in root.Elements("uniqueid"))
            {
                if (id.Attribute("type")?.Value is { Length: > 0 } t && id.Value.Trim() is { Length: > 0 } v)
                {
                    m.ProviderIds[NormalizeProvider(t)] = v;
                }
            }

            foreach (var key in new[] { "tmdb", "imdb", "tvdb" })
            {
                if (Text(key + "id") is { } v && !m.ProviderIds.ContainsKey(NormalizeProvider(key)))
                {
                    m.ProviderIds[NormalizeProvider(key)] = v;
                }
            }
        }
        catch (System.Xml.XmlException)
        {
            // a stub we cannot read still gives its artwork and marker
        }
    }
}
