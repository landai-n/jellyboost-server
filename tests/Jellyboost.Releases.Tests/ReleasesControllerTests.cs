using System.Security.Claims;
using Jellyboost.Grab;
using Jellyboost.Grab.Tests;
using Jellyboost.Releases;
using Jellyboost.Releases.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Jellyboost.Releases.Tests;

public sealed class ReleasesControllerTests : IDisposable
{
    private readonly FakeGrab _http = new();

    public void Dispose() => _http.Dispose();

    private const string StsPath = "/library/A.mkv";
    private readonly FakeFiles _files = new() { Files = [new ReleasesFile(Guid.NewGuid(), "A", StsPath, false, null)] };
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
        return new ReleasesController(Make.Service(_http, _files, _conn), withRights ? _rights : null)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } },
        };
    }

    private static int? Status<T>(ActionResult<T> r) => (r.Result as ObjectResult)?.StatusCode ?? (r.Result as StatusCodeResult)?.StatusCode;

    [Fact]
    public async Task Admin_IsAllowed()
    {
        _http.AddMovie(1, 603, "A", path: StsPath, tier: 4);

        var r = await Controller(Guid.NewGuid(), true).Get(Guid.NewGuid());

        Assert.NotNull(r.Value);
    }

    [Fact]
    public async Task DiscoverRequester_IsAllowed_OthersAreForbidden_WithoutCallingJellyboostGrab()
    {
        var requester = Guid.NewGuid();
        _rights.Allowed.Add(requester);

        Assert.NotNull((await Controller(requester, false).Get(Guid.NewGuid())).Value);

        var other = await Controller(Guid.NewGuid(), false).Get(Guid.NewGuid());
        Assert.IsType<ForbidResult>(other.Result);
        Assert.IsType<ForbidResult>((await Controller(Guid.NewGuid(), false).Search(Guid.NewGuid())).Result);
        Assert.IsType<ForbidResult>((await Controller(Guid.NewGuid(), false).CancelSearch(Guid.NewGuid())).Result);
        Assert.Equal(1, _http.Requests.Count(r => r.Path == "/lookup"));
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
        _http.Down = true;

        var r = await Controller(Guid.NewGuid(), true).Get(Guid.NewGuid());

        Assert.Equal(503, Status(r));
        var error = Assert.IsType<JellyboostReleasesError>(((ObjectResult)r.Result!).Value);
        Assert.Equal(reason, error.Reason);
    }

    [Fact]
    public async Task Search_Conflicts_And404()
    {
        _http.AddMovie(1, 603, "A", path: StsPath, tier: 1);
        var c = Controller(Guid.NewGuid(), true);
        var best = await c.Search(Guid.NewGuid());
        Assert.Equal(409, Status(best));
        Assert.Equal("already-best", ((JellyboostReleasesError)((ObjectResult)best.Result!).Value!).Reason);

        _files.Files = null;
        Assert.IsType<NotFoundResult>((await c.Search(Guid.NewGuid())).Result);
    }

    [Fact]
    public async Task OutOfSync_AnySignedInUser_PutsTheReplacedFileBack()
    {
        var user = Guid.NewGuid();
        _http.AddMovie(1, 603, "A", path: StsPath, tier: 1);
        _http.Files[1].Add(new GrabFileSummary { Id = 4, Path = "/library/before.mkv", State = "replaced" });

        // neither an administrator nor a Discover requester: "Out of sync" is open to everyone watching
        var r = await Controller(user, false, withRights: false).OutOfSync(Guid.NewGuid(), "dub");

        var done = Assert.Single(r.Value!.Reverted);
        Assert.Equal(("dub", null, "reverted"), (done.Kind, done.Language, done.Status));
        Assert.Single(_http.Requests, x => x.Route == "POST /files/4/restore");
    }

    [Fact]
    public async Task OutOfSync_NothingReplaced_Is404NothingToUndo()
    {
        _http.AddMovie(1, 603, "A", path: StsPath, tier: 1);

        var r = await Controller(Guid.NewGuid(), false).OutOfSync(Guid.NewGuid());

        Assert.Equal(404, Status(r));
        Assert.Equal("nothing-to-undo", ((JellyboostReleasesError)((ObjectResult)r.Result!).Value!).Reason);
    }

    [Fact]
    public async Task OutOfSync_BadKind_ArchivedFile_UnknownItem_AndUnavailable()
    {
        var c = Controller(Guid.NewGuid(), false);

        Assert.Equal(400, Status(await c.OutOfSync(Guid.NewGuid(), "audio")));

        _files.Files = [new ReleasesFile(Guid.NewGuid(), "A", StsPath, true, null)];
        Assert.Equal(404, Status(await c.OutOfSync(Guid.NewGuid())));
        Assert.Empty(_http.Requests); // an archived file has nothing replaced: jellyboost-grab is not asked

        _files.Files = null;
        Assert.IsType<NotFoundResult>((await c.OutOfSync(Guid.NewGuid())).Result);

        _files.Files = [new ReleasesFile(Guid.NewGuid(), "A", StsPath, false, null)];
        _conn.Connection = null;
        Assert.Equal(503, Status(await c.OutOfSync(Guid.NewGuid())));
    }
}
