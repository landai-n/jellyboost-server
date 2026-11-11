using Jellyboost.Discover.Clients;
using Jellyboost.Discover.Feeds;
using Jellyboost.Grab;
using Xunit;

namespace Jellyboost.Discover.Tests;

public class MissingTests
{
    private static readonly DateOnly Today = new(2026, 11, 11);

    /// <summary>S1: E1 on disk (grab), E2 in Jellyfin only, E3 missing. S2: E1 wanted, E2 downloading, E3 not aired. S3: all missing.</summary>
    private static GrabTitle Title()
    {
        var title = new GrabTitle { Id = 7, Kind = "series", TmdbId = 70 };
        void Add(int id, int s, int e, string? air, bool wanted = false, bool file = false)
            => title.Episodes.Items.Add(new GrabEpisode
            {
                Id = id, Season = s, Episode = e, Name = $"E{e}", AirDate = air, Wanted = wanted,
                File = file ? new GrabFileSummary { Id = id * 10 } : null,
            });
        Add(100, 0, 1, "2020-01-01"); // a special: left out
        Add(101, 1, 1, "2020-01-01", file: true);
        Add(102, 1, 2, "2020-01-08");
        Add(103, 1, 3, "2020-01-15");
        Add(201, 2, 1, "2026-10-01", wanted: true);
        Add(202, 2, 2, "2026-10-08", wanted: true);
        Add(203, 2, 3, "2026-12-01");
        Add(301, 3, 1, "2026-11-11");
        Add(302, 3, 2, null);
        title.Downloads.Add(new GrabDownload { Id = 1, TitleId = 7, EpisodeIds = [202], State = "downloading", Progress = 40 });
        title.Downloads.Add(new GrabDownload { Id = 2, TitleId = 7, EpisodeIds = [201], State = "failed", Progress = 90 });
        return title;
    }

    private static readonly HashSet<(int Season, int Episode)> Have = [(1, 2)];

    [Fact]
    public void EachEpisodeGetsItsState()
    {
        var seasons = MissingService.Build(Title(), Have, Today);

        Assert.Equal([1, 2, 3], seasons.Select(s => s.SeasonNumber));
        Assert.Equal(
            ["available", "available", "missing"],
            seasons[0].Episodes!.Select(e => e.State));
        Assert.Equal(
            ["requested", "downloading", "upcoming"],
            seasons[1].Episodes!.Select(e => e.State));
        Assert.Equal(0.4, seasons[1].Episodes![1].Progress!.Value, 3);
        // aired today counts as aired; no air date is upcoming
        Assert.Equal(["missing", "upcoming"], seasons[2].Episodes!.Select(e => e.State));
    }

    [Fact]
    public void SeasonsRollUpTheirEpisodes()
    {
        var seasons = MissingService.Build(Title(), Have, Today);

        Assert.Equal(("partial", 1), (seasons[0].State, seasons[0].MissingCount));
        Assert.Equal(("downloading", 0), (seasons[1].State, seasons[1].MissingCount));
        Assert.Equal(("missing", 1), (seasons[2].State, seasons[2].MissingCount));
        Assert.Equal("requested", MissingService.SeasonState(["requested", "upcoming"]));
        Assert.Equal("available", MissingService.SeasonState(["available", "upcoming"]));
        Assert.Equal("upcoming", MissingService.SeasonState(["upcoming"]));
        Assert.Equal("partial", MissingService.SeasonState(["requested", "missing"]));
    }

    [Fact]
    public void ASeasonWantsItsMissingAndUpcomingEpisodesOnly()
    {
        var ids = MissingService.EpisodeIdsToWant(Title(), Have, Today, [3, 1], []);

        Assert.Equal([301, 302, 103], ids);
    }

    [Fact]
    public void AnEpisodeIsWantedByItsGrabId()
    {
        Assert.Equal([103], MissingService.EpisodeIdsToWant(Title(), Have, Today, [], [(1, 3)]));
        // the season and one of its episodes: once
        Assert.Equal([301, 302], MissingService.EpisodeIdsToWant(Title(), Have, Today, [3], [(3, 1)]));
    }

    [Theory]
    [InlineData(1, 1)] // on disk
    [InlineData(1, 2)] // in Jellyfin
    [InlineData(2, 1)] // already asked
    [InlineData(2, 3)] // not aired
    [InlineData(9, 9)] // unknown
    public void AnEpisodeThatCannotBeAskedIsAConflict(int season, int episode)
    {
        var e = Assert.Throws<ServiceException>(() => MissingService.EpisodeIdsToWant(Title(), Have, Today, [], [(season, episode)]));
        Assert.Equal(System.Net.HttpStatusCode.Conflict, e.Status);
    }

    [Fact]
    public void ASeasonWithNothingMissingIsAConflict()
    {
        var e = Assert.Throws<ServiceException>(() => MissingService.EpisodeIdsToWant(Title(), Have, Today, [2], []));
        Assert.Equal(System.Net.HttpStatusCode.Conflict, e.Status);
    }

    [Fact]
    public void WithoutGrabTheSeasonsComeFromDiscover()
    {
        var have = new HashSet<(int Season, int Episode)> { (1, 1), (1, 2) };

        var partial = MissingService.FromDiscover(new JellyboostDiscoverSeasonInfo { SeasonNumber = 1, EpisodeCount = 5, Status = ItemStatus.Partial }, have);
        var missing = MissingService.FromDiscover(new JellyboostDiscoverSeasonInfo { SeasonNumber = 2, EpisodeCount = 8, Status = ItemStatus.Missing }, have);
        var requested = MissingService.FromDiscover(new JellyboostDiscoverSeasonInfo { SeasonNumber = 3, EpisodeCount = 8, Status = ItemStatus.Requested }, have);

        Assert.Equal(("partial", 3), (partial.State, partial.MissingCount));
        Assert.Equal(("missing", 8), (missing.State, missing.MissingCount));
        Assert.Equal(("requested", 0), (requested.State, requested.MissingCount));
        Assert.Null(missing.Episodes);
    }

    [Theory]
    [InlineData("/media/series/BEEF/Season 2/BEEF.S02E01.MULTi.1080p.WEB.x264-FW.mkv", 2, 1, 1)]
    [InlineData("/media/series/Show/Season 1/Show.s01e03-e04.mkv", 1, 3, 4)]
    [InlineData("/media/series/Show/Season 1/Show.S01E05E06.mkv", 1, 5, 6)]
    public void AFileNameGivesItsNumbers(string path, int season, int first, int last)
        => Assert.Equal((season, first, last), MissingService.NumbersOf(path));

    [Fact]
    public void AFileNameWithoutNumbersGivesNone()
    {
        Assert.Null(MissingService.NumbersOf("/media/series/Show/Season 1/Pilot.mkv"));
        Assert.Null(MissingService.NumbersOf(null));
    }
}
