using Jellyboost.Discover.Arr;
using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Tmdb;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class OverlayTests
{
    private static JellyboostDiscoverItem I(string type, int id) => new() { MediaType = type, TmdbId = id, Title = "x", Status = "stale", JellyfinId = "stale" };

    private static ArrSeason S(int n, bool monitored, int files, int aired, int total) => new() { SeasonNumber = n, Monitored = monitored, Files = files, Aired = aired, Total = total };

    private static ArrMedia Tv(params ArrSeason[] seasons) => new() { MediaType = "tv", Seasons = seasons.ToList() };

    [Fact]
    public void CombinesRadarrSonarrAndLibrary()
    {
        var arr = new Dictionary<string, ArrMedia>
        {
            ["movie:1"] = new() { Monitored = true },                  // wanted
            ["movie:2"] = new() { Monitored = true, HasFile = true },  // there
            ["tv:3"] = Tv(S(1, true, 8, 8, 8), S(2, true, 2, 8, 8)),   // S2 half done
            ["movie:4"] = new() { Monitored = false },                 // in Radarr, not wanted
        };
        var library = new Dictionary<string, string> { ["tv:3"] = "lib-3", ["movie:5"] = "lib-5" };

        var input = new[] { I("movie", 1), I("movie", 2), I("tv", 3), I("movie", 4), I("movie", 5), I("tv", 1) };
        var r = StatusOverlay.Apply(input, arr, library);

        Assert.Equal(new[] { "requested", "available", "partial", "missing", "available", "missing" }, r.Select(x => x.Status));
        Assert.Equal(new string?[] { null, null, "lib-3", null, "lib-5", null }, r.Select(x => x.JellyfinId));
        Assert.Equal("stale", input[0].Status); // inputs (cached lists) are not mutated
    }

    [Fact]
    public void SeriesStatusFromSeasons()
    {
        Assert.Equal("available", StatusOverlay.FromArr(Tv(S(1, false, 8, 0, 8), S(2, true, 5, 5, 10)))); // airing, up to date
        Assert.Equal("partial", StatusOverlay.FromArr(Tv(S(1, false, 8, 0, 8), S(2, false, 0, 0, 10))));  // S2 not wanted
        Assert.Equal("requested", StatusOverlay.FromArr(Tv(S(1, true, 0, 8, 8))));
        Assert.Equal("missing", StatusOverlay.FromArr(Tv(S(1, false, 0, 0, 8))));
    }

    [Fact]
    public void ListsEveryKnownStatusLikeTheOverlay()
    {
        var arr = new Dictionary<string, ArrMedia>
        {
            ["movie:1"] = new() { Monitored = true },
            ["tv:3"] = Tv(S(1, true, 8, 8, 8), S(2, false, 0, 0, 8)),
            ["movie:4"] = new() { Monitored = false },
            ["movie:6"] = new() { Monitored = true },
        };
        var library = new Dictionary<string, string> { ["tv:3"] = "lib-3", ["movie:5"] = "lib-5", ["movie:6"] = "lib-6" };

        var all = StatusOverlay.All(arr, library);

        Assert.Equal(new[] { "movie:5", "movie:6" }, all["available"].OrderBy(k => k));
        Assert.Equal(new[] { "tv:3" }, all["partial"]);
        Assert.Equal(new[] { "movie:1" }, all["requested"]);
        Assert.DoesNotContain("movie:4", all.Values.SelectMany(v => v));
    }

    [Fact]
    public void SeasonsPreferWhatJellyfinHas()
    {
        var tmdb = new[] { 1, 2, 3, 4 }.Select(n => new TmdbSeason { SeasonNumber = n, EpisodeCount = 8 }).ToList();
        var sonarr = Tv(S(1, false, 0, 0, 8), S(2, true, 0, 8, 8), S(3, false, 3, 0, 8));
        var jellyfin = new Dictionary<int, int> { [1] = 8, [4] = 2 };

        var r = FeedService.SeasonStatuses(tmdb, sonarr, jellyfin);

        Assert.Equal("available", r[1]); // all 8 in Jellyfin, though Sonarr has none
        Assert.Equal("requested", r[2]);
        Assert.Equal("partial", r[3]);
        Assert.Equal("partial", r[4]);   // Jellyfin only
        Assert.Equal("missing", FeedService.SeasonStatuses(tmdb, null, new Dictionary<int, int>())[1]);
    }
}
