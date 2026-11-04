using Jellyboost.Releases;
using Jellyboost.Releases.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyboost.Releases.Tests;

public sealed class ReleasesConnectionProviderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jb-rel-" + Guid.NewGuid().ToString("N")[..8]);

    public ReleasesConnectionProviderTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private ReleasesConnectionProvider Provider(JellyboostReleasesConfiguration config, Dictionary<string, string?>? env = null)
        => new(() => config, k => env is not null && env.TryGetValue(k, out var v) ? v : null, NullLogger<ReleasesConnectionProvider>.Instance);

    private string TokenFile(string content)
    {
        var f = Path.Combine(_dir, "token");
        File.WriteAllText(f, content);
        return f;
    }

    [Fact]
    public void Nothing_IsNotConfigured()
        => Assert.Null(Provider(new()).Get());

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
            new() { [ReleasesConnectionProvider.UrlVariable] = "http://env:8080", [ReleasesConnectionProvider.TokenFileVariable] = file });

        var c = p.Get()!;

        Assert.Equal("http://env:8080/", c.BaseUrl.ToString());
        Assert.Equal("abc123", c.Token);
        Assert.DoesNotContain("abc123", c.ToString());
    }

    [Fact]
    public void SettingsAreTheFallback_AndNoTokenFileMeansNoToken()
    {
        var c = Provider(new() { Url = "http://settings:1/api" }).Get()!;

        Assert.Equal("http://settings:1/api/", c.BaseUrl.ToString());
        Assert.Null(c.Token);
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
        Assert.Equal(ReleasesFailure.NotConfigured, Assert.Throws<ReleasesException>(() => p.Get()).Failure);

        File.Delete(file);
        var e = Assert.Throws<ReleasesException>(() => p.Get());
        Assert.Equal(ReleasesFailure.NotConfigured, e.Failure);
        Assert.DoesNotContain("second-token", e.Message);
    }
}
