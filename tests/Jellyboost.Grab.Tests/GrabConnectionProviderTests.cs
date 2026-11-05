using Jellyboost.Grab;
using Jellyboost.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyboost.Grab.Tests;

public sealed class GrabConnectionProviderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jb-grab-" + Guid.NewGuid().ToString("N")[..8]);

    public GrabConnectionProviderTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private GrabConnectionProvider Provider(JellyboostGrabConfiguration config, Dictionary<string, string?>? env = null)
        => new(() => config, k => env is not null && env.TryGetValue(k, out var v) ? v : null, NullLogger<GrabConnectionProvider>.Instance);

    private string TokenFile(string content)
    {
        var f = Path.Combine(_dir, "token");
        File.WriteAllText(f, content);
        return f;
    }

    [Fact]
    public void Defaults_AreEmpty_SoTheServiceAnnouncesItself()
    {
        var config = new JellyboostGrabConfiguration();

        Assert.Equal((string.Empty, string.Empty, string.Empty), (config.Url, config.TokenFile, config.Token));
        Assert.Equal("jellyboost-grab", JellyboostGrabConfiguration.Key);
        Assert.Equal("jellyboost-grab", Assert.Single(new GrabConfigurationFactory().GetConfigurations()).Key);
    }

    private sealed class Announced : IServiceRegistry
    {
        public (Uri Url, string Token)? Grab { get; set; }

        public bool TryGet(string name, out Uri url, out string token)
        {
            url = Grab?.Url!;
            token = Grab?.Token ?? string.Empty;
            return name == "jellyboost-grab" && Grab is not null;
        }

        public IReadOnlyList<RegisteredService> List() => [];

        public ServiceAuth Authenticate(string? name, string? token) => ServiceAuth.UnknownService;
    }

    [Fact]
    public void TheAnnouncedUrlAndToken_AreUsedWhenNothingIsTyped_AndFollowARotation()
    {
        var registry = new Announced { Grab = (new Uri("http://127.0.0.1:7980/"), "announced-1") };
        var p = new GrabConnectionProvider(() => new JellyboostGrabConfiguration(), _ => null, NullLogger<GrabConnectionProvider>.Instance, registry);

        var c = p.Get()!;
        Assert.Equal(("http://127.0.0.1:7980/", "announced-1"), (c.BaseUrl.ToString(), c.Token));

        registry.Grab = (new Uri("http://127.0.0.1:7981/"), "announced-2");
        Assert.Equal("announced-2", p.Get()!.Token);

        registry.Grab = null;
        Assert.Null(p.Get());
    }

    [Fact]
    public void ATypedUrlWins_WithTheTypedTokenOrElseTheAnnouncedOne()
    {
        var registry = new Announced { Grab = (new Uri("http://127.0.0.1:7980/"), "announced") };

        var withToken = new GrabConnectionProvider(() => new() { Url = "http://typed:1", Token = "typed" }, _ => null, NullLogger<GrabConnectionProvider>.Instance, registry).Get()!;
        var without = new GrabConnectionProvider(() => new() { Url = "http://typed:1" }, _ => null, NullLogger<GrabConnectionProvider>.Instance, registry).Get()!;

        Assert.Equal(("http://typed:1/", "typed"), (withToken.BaseUrl.ToString(), withToken.Token));
        Assert.Equal(("http://typed:1/", "announced"), (without.BaseUrl.ToString(), without.Token));
    }

    [Fact]
    public async Task TheClientCallsWhatTheServiceAnnounced()
    {
        var fake = new FakeGrab();
        var registry = new Announced { Grab = (FakeGrab.Url, FakeGrab.Token) };
        var client = new GrabClient(fake, new GrabConnectionProvider(() => new JellyboostGrabConfiguration(), _ => null, NullLogger<GrabConnectionProvider>.Instance, registry), NullLogger<GrabClient>.Instance);

        Assert.True(client.IsConfigured);
        await client.GetTitlesAsync(null, null, null, default);
        Assert.Equal("Bearer " + FakeGrab.Token, Assert.Single(fake.Requests).Auth);

        registry.Grab = null;
        Assert.False(client.IsConfigured);
    }

    [Fact]
    public void NoUrl_AndNoAnnouncement_IsNotConfigured()
        => Assert.Null(Provider(new() { Url = " " }).Get());

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://x/")]
    public void BadUrl_IsNotConfigured(string url)
        => Assert.Null(Provider(new() { Url = url }).Get());

    [Fact]
    public void EnvironmentWinsOverSettings_AndTokenIsReadFromTheFile()
    {
        var file = TokenFile("  abc123\n");
        var p = Provider(
            new() { Url = "http://settings:1/", TokenFile = "/nope" },
            new() { [GrabConnectionProvider.UrlVariable] = "http://env:8080", [GrabConnectionProvider.TokenFileVariable] = file });

        var c = p.Get()!;

        Assert.Equal("http://env:8080/", c.BaseUrl.ToString());
        Assert.Equal("abc123", c.Token);
        Assert.DoesNotContain("abc123", c.ToString());
    }

    [Fact]
    public void ATokenInTheSettingsServesWhenThereIsNoTokenFile_AndNoTokenAtAllMeansNone()
    {
        var typed = Provider(new() { Url = "http://settings:1/api", TokenFile = Path.Combine(_dir, "absent"), Token = " typed " }).Get()!;
        Assert.Equal("http://settings:1/api/", typed.BaseUrl.ToString());
        Assert.Equal("typed", typed.Token);

        Assert.Null(Provider(new() { Url = "http://settings:1", TokenFile = string.Empty }).Get()!.Token);
    }

    [Fact]
    public void TheTokenFileWinsOverTheTypedToken()
    {
        var file = TokenFile("from-file");

        Assert.Equal("from-file", Provider(new() { Url = "http://x/", TokenFile = file, Token = "typed" }).Get()!.Token);
    }

    [Fact]
    public void RotatedTokenIsPickedUp_MissingOrEmptyFileIsNotConfigured()
    {
        var file = TokenFile("one");
        var p = Provider(new() { Url = "http://x/", TokenFile = file });
        Assert.Equal("one", p.Get()!.Token);

        File.WriteAllText(file, "second-token");
        Assert.Equal("second-token", p.Get()!.Token);

        File.WriteAllText(file, "  ");
        Assert.Equal(GrabFailure.NotConfigured, Assert.Throws<GrabException>(() => p.Get()).Failure);

        File.Delete(file);
        var e = Assert.Throws<GrabException>(() => p.Get());
        Assert.Equal(GrabFailure.NotConfigured, e.Failure);
        Assert.DoesNotContain("second-token", e.Message);
    }
}
