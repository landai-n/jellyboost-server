using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jellyboost.Discover.Configuration;
using Jellyboost.Grab;
using Jellyfin.Server.Integration.Tests;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyboost.Integration.Tests;

/// <summary>
/// Upstream's <c>GET /System/Configuration/{key}</c> answers any signed-in user: the Jellyboost keys, which hold the
/// jellyboost-grab and TMDB secrets, are refused to non-administrators; upstream's keys answer as before.
/// </summary>
public sealed class ConfigurationGuardTests : IClassFixture<JellyfinApplicationFactory>
{
    private const string GrabToken = "grab-secret-4c1d9e";
    private const string GrabTokenFile = "/run/secrets/grab-token-file-7a2b";
    private const string TmdbToken = "tmdb-secret-93f0aa";

    private static readonly string[] Secrets = [GrabToken, GrabTokenFile, TmdbToken];

    private static readonly string[] JellyboostKeys =
    [
        "jellyboost-grab",
        "jellyboost-discover",
        "jellyboost-archive",
        "jellyboost-prune",
        "jellyboost-trailers",
        "JELLYBOOST-GRAB", // the store matches keys without regard to case
        "Jellyboost-Discover",
    ];

    private static readonly SemaphoreSlim Startup = new(1, 1);
    private static string? _adminToken;
    private static string? _viewerToken;

    private readonly JellyfinApplicationFactory _factory;

    public ConfigurationGuardTests(JellyfinApplicationFactory factory)
    {
        _factory = factory;
    }

    public static TheoryData<string> Keys()
    {
        var data = new TheoryData<string>();
        foreach (var key in JellyboostKeys)
        {
            data.Add(key);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public async Task JellyboostKey_IsRefusedToANonAdministrator(string key)
    {
        using var viewer = await ViewerAsync();

        using var response = await viewer.GetAsync("/System/Configuration/" + key);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        AssertNoSecret(await response.Content.ReadAsStringAsync(), key);
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public async Task JellyboostKey_NeedsSigningIn(string key)
    {
        using var anonymous = _factory.CreateClient();

        using var response = await anonymous.GetAsync("/System/Configuration/" + key);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Administrator_StillReadsTheJellyboostSettings_SecretsIncluded()
    {
        using var admin = await AdminAsync();

        using var grab = await admin.GetAsync("/System/Configuration/jellyboost-grab");
        Assert.Equal(HttpStatusCode.OK, grab.StatusCode);
        using var grabJson = JsonDocument.Parse(await grab.Content.ReadAsStringAsync());
        Assert.Equal(GrabToken, grabJson.RootElement.GetProperty("Token").GetString());
        Assert.Equal(GrabTokenFile, grabJson.RootElement.GetProperty("TokenFile").GetString());

        using var discover = await admin.GetAsync("/System/Configuration/jellyboost-discover");
        Assert.Equal(HttpStatusCode.OK, discover.StatusCode);
        using var discoverJson = JsonDocument.Parse(await discover.Content.ReadAsStringAsync());
        Assert.Equal(TmdbToken, discoverJson.RootElement.GetProperty("TmdbToken").GetString());

        foreach (var key in new[] { "jellyboost-archive", "jellyboost-prune", "jellyboost-trailers" })
        {
            using var other = await admin.GetAsync("/System/Configuration/" + key);
            Assert.True(other.StatusCode == HttpStatusCode.OK, key + ": " + other.StatusCode);
        }

        // and still saves them (unchanged upstream rule)
        using var save = await admin.PostAsync("/System/Configuration/jellyboost-grab", new StringContent(grabJson.RootElement.GetRawText(), System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NoContent, save.StatusCode);
    }

    [Theory]
    [InlineData("network")]
    [InlineData("encoding")]
    [InlineData("branding")]
    public async Task UpstreamKey_AnswersANonAdministratorAsBefore(string key)
    {
        using var viewer = await ViewerAsync();
        using var admin = await AdminAsync();

        using var asViewer = await viewer.GetAsync("/System/Configuration/" + key);
        using var asAdmin = await admin.GetAsync("/System/Configuration/" + key);

        Assert.Equal(HttpStatusCode.OK, asViewer.StatusCode);
        Assert.Equal(await asAdmin.Content.ReadAsStringAsync(), await asViewer.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/System/Configuration")]
    [InlineData("/Jellyboost/Discover/Rows")]
    [InlineData("/Jellyboost/Discover/Live")]
    [InlineData("/Jellyboost/Discover/Config/Effective")]
    [InlineData("/Jellyboost/Grab/settings")]
    [InlineData("/Jellyboost/Services")]
    [InlineData("/Jellyboost/Prune/Log")]
    [InlineData("/Jellyboost/Archive/Status")]
    [InlineData("/Jellyboost/Trailers/Status")]
    [InlineData("/Jellyboost/Languages/Status")]
    [InlineData("/Plugins")]
    public async Task NoOtherRoute_GivesANonAdministratorAJellyboostSecret(string url)
    {
        using var viewer = await ViewerAsync();

        using var response = await viewer.GetAsync(url);

        AssertNoSecret(await response.Content.ReadAsStringAsync(), url);
    }

    private static void AssertNoSecret(string body, string where)
    {
        foreach (var secret in Secrets)
        {
            Assert.False(body.Contains(secret, StringComparison.Ordinal), $"{where} gave away {secret}");
        }
    }

    private async Task<HttpClient> AdminAsync()
    {
        await EnsureUsersAsync();
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader + $", Token=\"{_adminToken}\"");
        return client;
    }

    private async Task<HttpClient> ViewerAsync()
    {
        await EnsureUsersAsync();
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader + $", Token=\"{_viewerToken}\"");
        return client;
    }

    private async Task EnsureUsersAsync()
    {
        await Startup.WaitAsync();
        try
        {
            if (_viewerToken is not null)
            {
                return;
            }

            using var admin = _factory.CreateClient();
            _adminToken = await AuthHelper.CompleteStartupAsync(admin);
            admin.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader + $", Token=\"{_adminToken}\"");

            // secrets in every Jellyboost setting that holds one; dead addresses, so nothing is called
            var config = _factory.Services.GetRequiredService<IServerConfigurationManager>();
            config.SaveConfiguration(JellyboostGrabConfiguration.Key, new JellyboostGrabConfiguration { Url = "http://127.0.0.1:9/", Token = GrabToken, TokenFile = GrabTokenFile });
            var discover = config.GetConfiguration<JellyboostDiscoverConfiguration>(JellyboostDiscoverConfiguration.Key);
            discover.TmdbBaseUrl = "http://127.0.0.1:9";
            discover.TmdbToken = TmdbToken;
            config.SaveConfiguration(JellyboostDiscoverConfiguration.Key, discover);

            using (var created = await admin.PostAsJsonAsync("/Users/New", new { Name = "config-viewer", Password = "viewer-pw-9" }))
            {
                Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
            }

            using var auth = new HttpRequestMessage(HttpMethod.Post, "/Users/AuthenticateByName") { Content = JsonContent.Create(new { Username = "config-viewer", Pw = "viewer-pw-9" }) };
            auth.Headers.TryAddWithoutValidation(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader);
            using var signIn = _factory.CreateClient();
            using var response = await signIn.SendAsync(auth);
            response.EnsureSuccessStatusCode();
            _viewerToken = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("AccessToken").GetString();
        }
        finally
        {
            Startup.Release();
        }
    }
}
