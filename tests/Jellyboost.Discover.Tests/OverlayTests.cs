using Jellyboost.Discover.Grab;
using Jellyboost.Grab;
using Jellyboost.Discover.Feeds;
using Jellyboost.Discover.Tmdb;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class OverlayTests
{
    private static JellyboostDiscoverItem I(string type, int id) => new() { MediaType = type, TmdbId = id, Title = "x", Status = "stale", JellyfinId = "stale" };

    private static GrabSeason S(int n, bool wanted, int onDisk, int aired, int total) => new() { Season = n, Wanted = wanted, OnDisk = onDisk, Aired = aired, Episodes = total };

    /// <summary>A series as jellyboost-grab lists it: the counts come from the seasons.</summary>
    private static GrabMedia Tv(bool follows, params GrabSeason[] seasons) => new()
    {
        MediaType = "tv",
        Wanted = follows,
        HasFile = seasons.Any(s => s.OnDisk > 0),
        Episodes = new GrabEpisodeCounts { Total = seasons.Sum(s => s.Episodes), Aired = seasons.Sum(s => s.Aired), OnDisk = seasons.Sum(s => s.OnDisk), Wanted = seasons.Where(s => s.Wanted).Sum(s => s.Episodes) },
        Seasons = seasons.ToList(),
    };

    [Fact]
    public void CombinesJellyboostGrabAndLibrary()
    {
        var grab = new Dictionary<string, GrabMedia>
        {
            ["movie:1"] = new() { Wanted = true },                  // wanted
            ["movie:2"] = new() { Wanted = true, HasFile = true },  // there
            ["tv:3"] = Tv(true, S(1, true, 8, 8, 8), S(2, true, 2, 8, 8)),   // S2 half done
            ["movie:4"] = new() { Wanted = false },                 // known, not wanted
        };
        var library = new Dictionary<string, string> { ["tv:3"] = "lib-3", ["movie:5"] = "lib-5" };

        var input = new[] { I("movie", 1), I("movie", 2), I("tv", 3), I("movie", 4), I("movie", 5), I("tv", 1) };
        var r = StatusOverlay.Apply(input, grab, library);

        Assert.Equal(new[] { "requested", "available", "partial", "missing", "available", "missing" }, r.Select(x => x.Status));
        Assert.Equal(new string?[] { null, null, "lib-3", null, "lib-5", null }, r.Select(x => x.JellyfinId));
        Assert.Equal("stale", input[0].Status); // inputs (cached lists) are not mutated
    }

    [Fact]
    public void SeriesStatusFromEpisodes()
    {
        Assert.Equal("available", StatusOverlay.FromGrab(Tv(true, S(1, false, 8, 8, 8), S(2, true, 5, 5, 10)))); // airing, up to date
        Assert.Equal("partial", StatusOverlay.FromGrab(Tv(false, S(1, false, 8, 8, 8), S(2, false, 0, 0, 10))));  // S2 not wanted
        Assert.Equal("partial", StatusOverlay.FromGrab(Tv(false, S(1, false, 8, 8, 8), S(2, false, 5, 5, 10))));  // up to date, but not following
        Assert.Equal("requested", StatusOverlay.FromGrab(Tv(false, S(1, true, 0, 8, 8))));
        Assert.Equal("requested", StatusOverlay.FromGrab(Tv(true, S(1, false, 0, 0, 8))));  // follows new episodes
        Assert.Equal("missing", StatusOverlay.FromGrab(Tv(false, S(1, false, 0, 0, 8))));
    }

    [Fact]
    public void ListsEveryKnownStatusLikeTheOverlay()
    {
        var grab = new Dictionary<string, GrabMedia>
        {
            ["movie:1"] = new() { Wanted = true },
            ["tv:3"] = Tv(true, S(1, true, 8, 8, 8), S(2, false, 0, 8, 8)), // S2 aired, not wanted, nothing there
            ["movie:4"] = new() { Wanted = false },
            ["movie:6"] = new() { Wanted = true },
        };
        var library = new Dictionary<string, string> { ["tv:3"] = "lib-3", ["movie:5"] = "lib-5", ["movie:6"] = "lib-6" };

        var all = StatusOverlay.All(grab, library);

        Assert.Equal(new[] { "movie:5", "movie:6" }, all["available"].OrderBy(k => k));
        Assert.Equal(new[] { "tv:3" }, all["partial"]);
        Assert.Equal(new[] { "movie:1" }, all["requested"]);
        Assert.DoesNotContain("movie:4", all.Values.SelectMany(v => v));
    }

    [Fact]
    public void SeasonsPreferWhatJellyfinHas()
    {
        var tmdb = new[] { 1, 2, 3, 4 }.Select(n => new TmdbSeason { SeasonNumber = n, EpisodeCount = 8 }).ToList();
        var grab = Tv(false, S(1, false, 0, 0, 8), S(2, true, 0, 8, 8), S(3, false, 3, 0, 8));
        var jellyfin = new Dictionary<int, int> { [1] = 8, [4] = 2 };

        var r = FeedService.SeasonStatuses(tmdb, grab, jellyfin);

        Assert.Equal("available", r[1]); // all 8 in Jellyfin, though jellyboost-grab has none
        Assert.Equal("requested", r[2]);
        Assert.Equal("partial", r[3]);
        Assert.Equal("partial", r[4]);   // Jellyfin only
        Assert.Equal("missing", FeedService.SeasonStatuses(tmdb, null, new Dictionary<int, int>())[1]);
    }
}
