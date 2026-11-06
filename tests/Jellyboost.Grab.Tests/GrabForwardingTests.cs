using Jellyboost.Grab;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyboost.Grab.Tests;

public sealed class GrabForwardingTests
{
    [Theory]
    [InlineData("GET", "downloads")]
    [InlineData("GET", "titles/12")]
    [InlineData("GET", "events")]
    [InlineData("PATCH", "settings")]
    [InlineData("POST", "titles/12/stop")]
    [InlineData("POST", "titles/12/upgrade")]
    [InlineData("POST", "titles/12/french-dub")]
    [InlineData("POST", "titles/12/dub")]
    [InlineData("POST", "settings/preview")]
    [InlineData("DELETE", "titles/12/upgrade")]
    [InlineData("DELETE", "downloads/3")]
    [InlineData("delete", "seeding/3")]
    public void TheDashboardsCalls_AreAllowed(string method, string path) => Assert.True(GrabForwarding.IsAllowed(method, path));

    [Theory]
    [InlineData("POST", "lookup")]
    [InlineData("DELETE", "files/1")]
    [InlineData("POST", "files/1/restore")]
    [InlineData("POST", "titles")]
    [InlineData("PATCH", "titles/1")]
    [InlineData("GET", "titles/1/../../x")]
    [InlineData("GET", "titles/1/files")]
    [InlineData("POST", "settings")]
    [InlineData("POST", "settings/preview/x")]
    [InlineData("PATCH", "downloads")]
    public void AnythingElse_IsNot(string method, string path) => Assert.False(GrabForwarding.IsAllowed(method, path));

    [Fact]
    public async Task Forward_PassesTheCallAndGrabsAnswerUnchanged()
    {
        var fake = new FakeGrab();
        fake.AddMovie(1, 603, "The Matrix");
        var client = new GrabClient(fake, new StaticGrabConnectionProvider(new GrabConnection(FakeGrab.Url, FakeGrab.Token)), NullLogger<GrabClient>.Instance);

        var found = await client.ForwardAsync(HttpMethod.Get, "titles?kind=movie", null, default);
        var missing = await client.ForwardAsync(HttpMethod.Get, "titles/99", null, default);

        Assert.Equal(200, found.Status);
        Assert.Contains("The Matrix", found.Body, StringComparison.Ordinal);
        Assert.Equal((404, "kind=movie", "Bearer " + FakeGrab.Token), (missing.Status, fake.Requests[0].Query, fake.Requests[0].Auth));
        Assert.Contains("error", missing.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Forward_Unreachable_Throws()
    {
        var fake = new FakeGrab { Down = true };
        var client = new GrabClient(fake, new StaticGrabConnectionProvider(new GrabConnection(FakeGrab.Url, FakeGrab.Token)), NullLogger<GrabClient>.Instance);

        var e = await Assert.ThrowsAsync<GrabException>(() => client.ForwardAsync(HttpMethod.Get, "health", null, default));
        Assert.Equal(GrabFailure.Unreachable, e.Failure);
    }
}
