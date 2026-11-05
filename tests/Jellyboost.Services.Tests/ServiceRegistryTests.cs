using Jellyboost.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyboost.Services.Tests;

public sealed class ServiceRegistryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jb-svc-" + Guid.NewGuid().ToString("N")[..8]);

    public ServiceRegistryTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private ServiceRegistry Registry(string? dir = null) => new(new ServiceRegistryOptions { Directory = dir ?? _dir }, NullLogger<ServiceRegistry>.Instance);

    private void Announce(string name, string token = "tok-1", string url = "http://127.0.0.1:7980", string version = "1.0.0", string? folder = null)
    {
        var d = Path.Combine(_dir, folder ?? name);
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "service.json"), $$"""{"name":"{{name}}","url":"{{url}}","token":"{{token}}","version":"{{version}}"}""");
    }

    [Fact]
    public void AMissingFolderSwitchesTheFeatureOff()
    {
        var r = Registry(Path.Combine(_dir, "nope"));

        r.Scan();

        Assert.Empty(r.List());
        Assert.False(r.TryGet("jellyboost-grab", out _, out _));
        Assert.Equal(ServiceAuth.UnknownService, r.Authenticate("jellyboost-grab", "x"));
    }

    [Fact]
    public void AnAnnouncedServiceIsFound_WithUrlTokenAndVersion()
    {
        Announce("jellyboost-grab");
        var r = Registry();

        r.Scan();

        Assert.True(r.TryGet("jellyboost-grab", out var url, out var token));
        Assert.Equal(("http://127.0.0.1:7980/", "tok-1"), (url.ToString(), token));
        var s = Assert.Single(r.List());
        Assert.Equal(("jellyboost-grab", "1.0.0"), (s.Name, s.Version));
        Assert.DoesNotContain("tok-1", s.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void BrokenAnnouncements_AreIgnored()
    {
        Announce("a", folder: "other");          // the name is not the folder's
        Announce("b", token: string.Empty);      // no token
        Announce("c", url: "ftp://x");           // not http
        Directory.CreateDirectory(Path.Combine(_dir, "d"));
        File.WriteAllText(Path.Combine(_dir, "d", "service.json"), "{not json");
        Directory.CreateDirectory(Path.Combine(_dir, "empty"));
        var r = Registry();

        r.Scan();

        Assert.Empty(r.List());
    }

    [Fact]
    public void ARotatedTokenInvalidatesTheOldOne_AndAServiceThatWentIsUnknown()
    {
        Announce("jellyboost-grab");
        var r = Registry();
        r.Scan();
        Assert.Equal(ServiceAuth.Ok, r.Authenticate("jellyboost-grab", "tok-1"));

        Announce("jellyboost-grab", token: "tok-2", version: "1.0.1");
        r.Scan();

        Assert.Equal(ServiceAuth.BadToken, r.Authenticate("jellyboost-grab", "tok-1"));
        Assert.Equal(ServiceAuth.Ok, r.Authenticate("jellyboost-grab", "tok-2"));
        Assert.Equal("1.0.1", Assert.Single(r.List()).Version);

        File.Delete(Path.Combine(_dir, "jellyboost-grab", "service.json"));
        r.Scan();
        Assert.Equal(ServiceAuth.UnknownService, r.Authenticate("jellyboost-grab", "tok-2"));
        Assert.False(r.TryGet("jellyboost-grab", out _, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("tok-")]
    [InlineData("tok-12")]
    [InlineData("TOK-1")]
    public void OnlyTheExactTokenIsAccepted(string? sent)
    {
        Announce("jellyboost-grab");
        var r = Registry();
        r.Scan();

        Assert.Equal(ServiceAuth.BadToken, r.Authenticate("jellyboost-grab", sent));
        Assert.Equal(ServiceAuth.UnknownService, r.Authenticate(null, "tok-1"));
        Assert.Equal(ServiceAuth.UnknownService, r.Authenticate("someone-else", "tok-1"));
    }
}
