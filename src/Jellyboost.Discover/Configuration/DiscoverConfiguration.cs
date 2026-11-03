using System.Xml.Serialization;

namespace Jellyboost.Discover.Configuration;

[XmlType("ServiceConfig")] // XML names stay those of the plugin
public class JellyboostDiscoverServiceConfig
{
    /// <summary>TMDB watch-provider id (Netflix = 8, Prime Video = 119...).</summary>
    public int ProviderId { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
}

public static class CatalogSorts
{
    public const string Popular = "popular"; // TMDB popularity
    public const string Recent = "recent";   // latest released first (already out)
    public const string Rated = "rated";     // best rated, with enough votes to mean something

    public static readonly string[] All = { Popular, Recent, Rated };
}

public static class RowKinds
{
    public const string Top10 = "top10";     // official Netflix Top 10 (Netflix only)
    public const string New = "new";         // released recently, sorted by popularity
    public const string Recent = "recent";   // first seen in the provider catalogue recently
    public const string Popular = "popular"; // popular titles of the last two years

    public static readonly string[] All = { Top10, New, Recent, Popular };
}

[XmlType("RowConfig")]
public class JellyboostDiscoverRowConfig
{
    public string Kind { get; set; } = RowKinds.New;
    public int ProviderId { get; set; }
    /// <summary>"all", "movie" or "tv".</summary>
    public string MediaType { get; set; } = "all";
    public bool Enabled { get; set; } = true;

    public string Id => $"{Kind}-{ProviderId}-{MediaType}";
}

/// <summary>
/// Settings of Jellyboost Discover, stored by the server as <c>config/jellyboost-discover.xml</c> under
/// <see cref="Key"/> and edited through <c>GET/POST /System/Configuration/jellyboost-discover</c>.
/// </summary>
[XmlRoot("DiscoverConfiguration")]
public class JellyboostDiscoverConfiguration
{
    /// <summary>The named-configuration key.</summary>
    public const string Key = "jellyboost-discover";

    /// <summary>The real TMDB API root.</summary>
    public const string DefaultTmdbBaseUrl = "https://api.themoviedb.org/3";

    /// <summary>TMDB API root; not shown in the dashboard, so e2e tests can point it at a stub.</summary>
    public string TmdbBaseUrl { get; set; } = DefaultTmdbBaseUrl;


    /// <summary>TMDB API Read Access Token (or v3 API key): lists, details, search.</summary>
    public string TmdbToken { get; set; } = string.Empty;
    /// <summary>TMDB language ("fr"); empty = Jellyfin's preferred metadata language.</summary>
    public string MetadataLanguage { get; set; } = string.Empty;

    /// <summary>Radarr as seen from the Jellyfin server; empty = not configured.</summary>
    public string RadarrUrl { get; set; } = string.Empty;
    public string RadarrApiKey { get; set; } = string.Empty;
    public int RadarrQualityProfileId { get; set; }
    public string RadarrRootFolder { get; set; } = string.Empty;
    /// <summary>When Radarr may grab a movie: announced, inCinemas or released.</summary>
    public string RadarrMinimumAvailability { get; set; } = "released";

    /// <summary>Sonarr as seen from the Jellyfin server; empty = not configured.</summary>
    public string SonarrUrl { get; set; } = string.Empty;
    public string SonarrApiKey { get; set; } = string.Empty;
    public int SonarrQualityProfileId { get; set; }
    public string SonarrRootFolder { get; set; } = string.Empty;

    /// <summary>Jellyfin user ids allowed to request; empty = everyone.</summary>
    public List<string> RequestUsers { get; set; } = new();

    /// <summary>ISO 3166-1 country used for watch providers and the Netflix Top 10.</summary>
    public string Region { get; set; } = "FR";
    /// <summary>Days a title counts as "new" (release date) on the New releases rows.</summary>
    public int NewReleaseDays { get; set; } = 90;
    /// <summary>Days a title stays on the Recently added rows after it first appears in a catalogue.</summary>
    public int RecentlyAddedDays { get; set; } = 14;
    /// <summary>Minimum TMDB vote count on New/Popular rows, hides obscure titles.</summary>
    public int MinVoteCount { get; set; } = 10;
    /// <summary>Show the row of platform tiles on the Jellyfin home page.</summary>
    public bool ShowOnHome { get; set; } = true;
    /// <summary>Where that row goes: -1 = after all home sections, N = after section N (0 = first).</summary>
    public int HomePosition { get; set; } = -1;
    /// <summary>"Recommended for you" on the home page: unwatched titles of the library, from each user's history.</summary>
    public bool RecommendationsOnHome { get; set; } = true;
    /// <summary>"Recommended for you" in Discover: titles not in the library, from each user's history.</summary>
    public bool RecommendationsInDiscover { get; set; } = true;

    public List<JellyboostDiscoverServiceConfig> Services { get; set; } = new();
    public List<JellyboostDiscoverRowConfig> Rows { get; set; } = new();

    public static List<JellyboostDiscoverServiceConfig> DefaultServices() => new()
    {
        new() { ProviderId = 8, Name = "Netflix" },
        new() { ProviderId = 119, Name = "Prime Video" },
        new() { ProviderId = 337, Name = "Disney+" },
        new() { ProviderId = 381, Name = "Canal+" },
        new() { ProviderId = 350, Name = "Apple TV+" },
        new() { ProviderId = 1899, Name = "HBO Max" },
        new() { ProviderId = 531, Name = "Paramount+" },
    };

    public static List<JellyboostDiscoverRowConfig> DefaultRows(IEnumerable<JellyboostDiscoverServiceConfig> services)
    {
        var rows = new List<JellyboostDiscoverRowConfig>();
        foreach (var s in services)
        {
            if (s.ProviderId == 8)
            {
                rows.Add(new() { Kind = RowKinds.Top10, ProviderId = 8 });
            }

            rows.Add(new() { Kind = RowKinds.New, ProviderId = s.ProviderId });
            rows.Add(new() { Kind = RowKinds.Recent, ProviderId = s.ProviderId });
            rows.Add(new() { Kind = RowKinds.Popular, ProviderId = s.ProviderId });
        }

        return rows;
    }

    /// <summary>Services, falling back to the defaults when none are configured.</summary>
    public List<JellyboostDiscoverServiceConfig> EffectiveServices() => Services.Count > 0 ? Services : DefaultServices();

    /// <summary>Rows, falling back to the defaults when none are configured.</summary>
    public List<JellyboostDiscoverRowConfig> EffectiveRows() => Rows.Count > 0 ? Rows : DefaultRows(EffectiveServices());
}
