using System.Net;
using Jellyboost.Releases;
using Xunit;

namespace Jellyboost.Releases.Tests;

public class ReleasesClientTests
{
    [Fact]
    public async Task Lookup_SendsBearerTokenAndPaths_AndParsesItems()
    {
        var h = new FakeReleasesHandler { Handler = (_, _) => (HttpStatusCode.OK, "{\"items\":[" + Make.Item("radarr", 5, 4, 2, Make.Walk(9, "downloading")) + "]}") };

        var items = await Make.Client(h).LookupAsync(["/data/movies/A/A.mkv"], default);

        var r = Assert.Single(h.Requests);
        Assert.Equal("/lookup", r.Path);
        Assert.Equal("Bearer " + FakeReleasesHandler.Token, r.Auth);
        Assert.Contains("/data/movies/A/A.mkv", r.Body);
        var i = Assert.Single(items);
        Assert.Equal(("radarr", 5, 4, 2), (i.App, i.Id, i.Tier, i.EffectiveTier));
        Assert.True(i.Walk!.IsActive);
        Assert.Equal(12.5, i.Walk.Progress);
    }

    [Fact]
    public async Task NoConnection_IsNotConfigured_AndNothingIsSent()
    {
        var h = new FakeReleasesHandler();
        var e = await Assert.ThrowsAsync<ReleasesException>(() => Make.Client(h, new FixedConnection { Connection = null }).LookupAsync(["/a"], default));

        Assert.Equal(ReleasesFailure.NotConfigured, e.Failure);
        Assert.Empty(h.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, ReleasesFailure.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, ReleasesFailure.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound, ReleasesFailure.NotFound)]
    [InlineData(HttpStatusCode.BadRequest, ReleasesFailure.BadRequest)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, ReleasesFailure.BadRequest)]
    [InlineData(HttpStatusCode.BadGateway, ReleasesFailure.Unreachable)]
    [InlineData(HttpStatusCode.InternalServerError, ReleasesFailure.Unreachable)]
    public async Task Errors_AreMapped_AndNeverCarryTheToken(HttpStatusCode status, ReleasesFailure expected)
    {
        var h = new FakeReleasesHandler { Handler = (_, _) => (status, "{\"error\":\"boom\"}") };

        var e = await Assert.ThrowsAsync<ReleasesException>(() => Make.Client(h).StartWalksAsync(["/a"], default));

        Assert.Equal(expected, e.Failure);
        Assert.DoesNotContain(FakeReleasesHandler.Token, e.Message);
    }

    [Fact]
    public async Task WrongToken_IsUnauthorized()
    {
        var h = new FakeReleasesHandler();
        var c = new FixedConnection { Connection = new ReleasesConnection(new Uri("http://releases.test/"), "other") };

        var e = await Assert.ThrowsAsync<ReleasesException>(() => Make.Client(h, c).LookupAsync(["/a"], default));

        Assert.Equal(ReleasesFailure.Unauthorized, e.Failure);
        Assert.DoesNotContain("other", e.Message);
    }

    [Fact]
    public async Task ConnectionFailureAndTimeout_AreUnreachable()
    {
        var down = new FakeReleasesHandler { Throw = new HttpRequestException("connection refused with Bearer " + FakeReleasesHandler.Token) };
        var e1 = await Assert.ThrowsAsync<ReleasesException>(() => Make.Client(down).LookupAsync(["/a"], default));
        Assert.Equal(ReleasesFailure.Unreachable, e1.Failure);
        Assert.DoesNotContain(FakeReleasesHandler.Token, e1.Message);

        var slow = new FakeReleasesHandler { Throw = new TaskCanceledException() };
        var e2 = await Assert.ThrowsAsync<ReleasesException>(() => Make.Client(slow).LookupAsync(["/a"], default));
        Assert.Equal(ReleasesFailure.Unreachable, e2.Failure);
    }

    [Fact]
    public async Task StartWalks_ParsesTickets_AndCancelMapsNotFoundToFalse()
    {
        var h = new FakeReleasesHandler
        {
            Handler = (route, _) => route switch
            {
                "POST /walks" => (HttpStatusCode.Created, """{"walks":[{"id":3,"app":"radarr","itemId":5,"created":true},{"id":4,"created":false}]}"""),
                "DELETE /walks/3" => (HttpStatusCode.OK, """{"cancelled":3}"""),
                _ => (HttpStatusCode.NotFound, """{"error":"no active walk with this id"}"""),
            },
        };
        var c = Make.Client(h);

        var tickets = await c.StartWalksAsync(["/a"], default);

        Assert.Equal([(3, true), (4, false)], tickets.Select(t => (t.Id, t.Created)));
        Assert.True(await c.CancelWalkAsync(3, default));
        Assert.False(await c.CancelWalkAsync(8, default));
    }
}
