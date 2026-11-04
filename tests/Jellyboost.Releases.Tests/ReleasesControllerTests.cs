using System.Net;
using System.Security.Claims;
using Jellyboost.Releases;
using Jellyboost.Releases.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Jellyboost.Releases.Tests;

public sealed class ReleasesControllerTests : IDisposable
{
    private readonly FakeReleasesHandler _http = new();

    public void Dispose() => _http.Dispose();

    private readonly FakeFiles _files = new() { Files = [new ReleasesFile(Guid.NewGuid(), "A", "/library/A.mkv", false, null)] };
    private readonly FixedConnection _conn = new();
    private readonly FakeRights _rights = new();

    private ReleasesController Controller(Guid? user, bool admin, bool withRights = true)
    {
        var claims = new List<Claim>();
        if (user is not null)
        {
            claims.Add(new Claim("Jellyfin-UserId", user.Value.ToString("N")));
        }

        if (admin)
        {
            claims.Add(new Claim(ClaimTypes.Role, "Administrator"));
        }

        var identity = new ClaimsIdentity(claims, "test");
        return new ReleasesController(new ReleasesService(Make.Client(_http, _conn), _files, _conn), withRights ? _rights : null)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } },
        };
    }

    private static int? Status<T>(ActionResult<T> r) => (r.Result as ObjectResult)?.StatusCode ?? (r.Result as StatusCodeResult)?.StatusCode;

    [Fact]
    public async Task Admin_IsAllowed()
    {
        _http.Handler = (_, _) => (HttpStatusCode.OK, "{\"items\":[" + Make.Item("radarr", 1, 4, 4) + "]}");

        var r = await Controller(Guid.NewGuid(), true).Get(Guid.NewGuid());

        Assert.NotNull(r.Value);
    }

    [Fact]
    public async Task DiscoverRequester_IsAllowed_OthersAreForbidden_WithoutCallingArrReleases()
    {
        var requester = Guid.NewGuid();
        _rights.Allowed.Add(requester);
        _http.Handler = (_, _) => (HttpStatusCode.OK, """{"items":[]}""");

        Assert.NotNull((await Controller(requester, false).Get(Guid.NewGuid())).Value);

        var other = await Controller(Guid.NewGuid(), false).Get(Guid.NewGuid());
        Assert.IsType<ForbidResult>(other.Result);
        Assert.IsType<ForbidResult>((await Controller(Guid.NewGuid(), false).Search(Guid.NewGuid())).Result);
        Assert.IsType<ForbidResult>((await Controller(Guid.NewGuid(), false).CancelSearch(Guid.NewGuid())).Result);
        Assert.Single(_http.Requests);
    }

    [Fact]
    public async Task WithoutDiscover_OnlyAdminsAreAllowed()
    {
        var u = Guid.NewGuid();
        _rights.Allowed.Add(u);

        Assert.IsType<ForbidResult>((await Controller(u, false, withRights: false).Get(Guid.NewGuid())).Result);
    }

    [Theory]
    [InlineData(false, "not-configured")]
    [InlineData(true, "unreachable")]
    public async Task Unavailable_Is503WithReason(bool configured, string reason)
    {
        _conn.Connection = configured ? _conn.Connection : null;
        _http.Throw = new HttpRequestException("down");

        var r = await Controller(Guid.NewGuid(), true).Get(Guid.NewGuid());

        Assert.Equal(503, Status(r));
        var error = Assert.IsType<JellyboostReleasesError>(((ObjectResult)r.Result!).Value);
        Assert.Equal(reason, error.Reason);
    }

    [Fact]
    public async Task Search_Conflicts_And404()
    {
        _http.Handler = (_, _) => (HttpStatusCode.OK, "{\"items\":[" + Make.Item("radarr", 1, 1, 1) + "]}");
        var c = Controller(Guid.NewGuid(), true);
        var best = await c.Search(Guid.NewGuid());
        Assert.Equal(409, Status(best));
        Assert.Equal("already-best", ((JellyboostReleasesError)((ObjectResult)best.Result!).Value!).Reason);

        _files.Files = null;
        Assert.IsType<NotFoundResult>((await c.Search(Guid.NewGuid())).Result);
    }
}
