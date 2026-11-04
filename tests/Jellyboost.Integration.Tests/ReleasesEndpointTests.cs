using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Jellyboost.Archive;
using Jellyboost.Archive.Arr;
using Jellyboost.Data.Entities;
using Jellyboost.Discover.Configuration;
using Jellyboost.Releases;
using Jellyfin.Server.Integration.Tests;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>A scriptable arr-releases: records every request, answers like service/arr_releases/api.py.</summary>
public sealed class FakeArrReleases : HttpMessageHandler
{
    public const string Token = "integration-token";

    private readonly object _gate = new();
    private readonly List<(string Route, string? Auth, string Body)> _requests = [];

    public IReadOnlyList<(string Route, string? Auth, string Body)> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    /// <summary>Gets or sets the answer to POST /lookup.</summary>
    public string Lookup { get; set; } = """{"items":[]}""";

    /// <summary>Gets or sets an answer computed from the request body; takes precedence over <see cref="Lookup"/>.</summary>
    public Func<string, string>? LookupFor { get; set; }

    /// <summary>Gets or sets a value indicating whether the service is unreachable.</summary>
    public bool Down { get; set; }

    public void Reset()
    {
        lock (_gate)
        {
            _requests.Clear();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var route = request.Method.Method + " " + request.RequestUri!.AbsolutePath;
        lock (_gate)
        {
            _requests.Add((route, request.Headers.Authorization?.ToString(), body));
        }

        if (Down)
        {
            throw new HttpRequestException("down");
        }

        var (status, text) = route switch
        {
            _ when request.Headers.Authorization?.ToString() != "Bearer " + Token => (HttpStatusCode.Unauthorized, """{"error":"unauthorized"}"""),
            "POST /lookup" => (HttpStatusCode.OK, LookupFor?.Invoke(body) ?? Lookup),
            "POST /rescan" => (HttpStatusCode.Accepted, """{"queued":true}"""),
            "POST /walks" => (HttpStatusCode.Created, """{"walks":[{"id":42,"app":"radarr","itemId":5,"created":true}]}"""),
            _ => (HttpStatusCode.NotFound, """{"error":"not found"}"""),
        };
        return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }
}

/// <summary>The archive test server with arr-releases replaced by <see cref="FakeArrReleases"/>.</summary>
public sealed class ReleasesFactory : ArchiveFactory
{
    public ReleasesFactory()
    {
    }

    internal ReleasesFactory(ArchiveFactoryOptions options)
        : base(options)
    {
    }

    public FakeArrReleases Releases { get; } = new();

    /// <summary>Gets the timing of the preparation worker: quick, so the tests do not wait for the production delays.</summary>
    public ReleasesPreparationOptions Preparation { get; } = new()
    {
        Tick = TimeSpan.FromMilliseconds(100),
        PollInitial = TimeSpan.FromMilliseconds(50),
        PollMax = TimeSpan.FromMilliseconds(200),
        ReleasesRescanGap = TimeSpan.FromMilliseconds(100),
        ArrTimeout = TimeSpan.FromSeconds(60),
    };

    public bool Configured { get; set; } = true;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IReleasesConnectionProvider>(new TestConnection(this));
            services.AddSingleton(Preparation);
            services.AddHttpClient(ReleasesClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Releases);
        });
    }

    private sealed class TestConnection : IReleasesConnectionProvider
    {
        private readonly ReleasesFactory _factory;

        public TestConnection(ReleasesFactory factory) => _factory = factory;

        public ReleasesConnection? Get() => _factory.Configured ? new ReleasesConnection(new Uri("http://arr-releases.test/"), FakeArrReleases.Token) : null;
    }
}

[Collection("Archive")]
public sealed partial class ReleasesEndpointTests : ArchiveTestBase, IClassFixture<ReleasesFactory>
{
    private readonly ReleasesFactory _r;

    public ReleasesEndpointTests(ReleasesFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
        _r = factory;
        _r.Releases.LookupFor = null;
        _r.Releases.Down = false;
        _r.Configured = true;
        _f.Disk.FreeBytes = null;
    }

    private static string Lookup(int tier, string? walk = null)
        => $$"""{"items":[{"app":"radarr","id":5,"title":"M","originalLanguage":"English","tier":{{tier}},"effectiveTier":{{tier}},"dub":{"status":"yes"},"walk":{{walk ?? "null"}}}]}""";

    private async Task<HttpClient> CamelClientAsync()
    {
        var client = await ClientAsync();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json; profile=\"CamelCase\"");
        return client;
    }

    private async Task<(string Library, string File, Guid Id)> MovieAsync(string name)
    {
        var lib = await AddLibraryAsync("movies-" + name, MediaBrowser.Model.Entities.CollectionTypeOptions.movies, "Movie");
        var file = Fake(Path.Combine(lib, name + " (2020)", name + " (2020).mkv"), 2048);
        await ScanAsync();
        return (lib, file, Library.FindByPath(file, false)!.Id);
    }

    [Fact]
    public async Task WithoutAuth_IsUnauthorized()
    {
        using var client = _f.CreateClient();

        using var response = await client.GetAsync($"/Jellyboost/Releases/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Tier_OfAnArchivedMovie_AsksWithTheStsPath_AndNeverTouchesLts()
    {
        var (lib, file, id) = await MovieAsync("Archived");
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [id]), CancellationToken.None);
        Assert.StartsWith(_f.Lts, row.LtsPath, StringComparison.Ordinal);
        Assert.True(Inventory.IsArchivedItem(id));
        var snapshot = new ArrSnapshot
        {
            Captured = true,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Tiers = [new ArrTier(file, "4", "T4", "4", "T4", "radarr", 5, JsonSerializer.Deserialize<JsonElement>("""{"title":"Archived"}"""))],
        };
        await Inventory.MutateAsync(row.FileId, r => r.ArrSnapshot = ArrSnapshotJson.Serialize(snapshot), CancellationToken.None);
        _r.Releases.Lookup = """{"items":[]}"""; // the arr dropped the missing file: only the snapshot is left
        _r.Releases.Reset();
        _f.Log.Reset();
        using var atime = new AtimeWatch(row.LtsPath, _f.Lts);
        var client = await CamelClientAsync();

        using var response = await client.GetAsync($"/Jellyboost/Releases/{id}");

        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var json = JsonDocument.Parse(text);
        Assert.Equal("snapshot", json.RootElement.GetProperty("source").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("archivedCount").GetInt32());
        Assert.Equal(4, json.RootElement.GetProperty("summary").GetProperty("worstTier").GetInt32());
        var requests = _r.Releases.Requests;
        Assert.NotEmpty(requests);
        Assert.All(requests, r =>
        {
            Assert.Equal("Bearer " + FakeArrReleases.Token, r.Auth);
            Assert.Contains(file.Replace("\\", "\\\\", StringComparison.Ordinal), r.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(_f.Lts, r.Body, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(FakeArrReleases.Token, text, StringComparison.Ordinal);
        Assert.Empty(_f.Log.LtsHits);
        atime.AssertUntouched();
    }

    [Fact]
    public async Task Search_OfAnArchivedMovie_RestoresItFirst_ThenStartsAWalkOnTheStsPath()
    {
        var (lib, file, id) = await MovieAsync("Upgrade");
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [id]), CancellationToken.None);
        _r.Releases.Lookup = Lookup(4);
        _r.Releases.Reset();
        var client = await CamelClientAsync();

        using var response = await client.PostAsync($"/Jellyboost/Releases/{id}/Search", null);

        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(text);
        Assert.Equal(1, json.RootElement.GetProperty("started").GetInt32());
        Assert.Equal("restoring", Phase(json.RootElement.GetProperty("item")));
        await UntilAsync(() => _r.Releases.Requests.Any(r => r.Route == "POST /walks"), "the walk to start");
        Assert.False(Inventory.IsArchivedItem(id));
        Assert.True(File.Exists(file));
        var walk = Assert.Single(_r.Releases.Requests, r => r.Route == "POST /walks");
        Assert.Contains(Path.GetFileName(file), walk.Body, StringComparison.Ordinal);
        Assert.All(_r.Releases.Requests, r => Assert.DoesNotContain(row.LtsPath, r.Body, StringComparison.Ordinal));
        Assert.All(_r.Releases.Requests, r => Assert.DoesNotContain(_f.Lts, r.Body, StringComparison.Ordinal));
        await UntilAsync(async () => Phase(await GetJsonAsync(client, id)) is null, "the pending search to be gone");
    }

    [Fact]
    public async Task Search_AtBestTier_IsAConflict_AndUnknownItemIsNotFound()
    {
        var (_, _, id) = await MovieAsync("Best");
        _r.Releases.Lookup = Lookup(1);
        var client = await CamelClientAsync();

        using var best = await client.PostAsync($"/Jellyboost/Releases/{id}/Search", null);
        using var missing = await client.GetAsync($"/Jellyboost/Releases/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Conflict, best.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task ArrReleasesDownOrNotConfigured_Is503_WithAReason()
    {
        var (_, _, id) = await MovieAsync("Down");
        var client = await CamelClientAsync();

        _r.Releases.Down = true;
        using var down = await client.GetAsync($"/Jellyboost/Releases/{id}");
        _r.Releases.Down = false;
        _r.Configured = false;
        _r.Releases.Reset();
        using var unconfigured = await client.GetAsync($"/Jellyboost/Releases/{id}");
        _r.Configured = true;

        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        Assert.Equal("unreachable", JsonDocument.Parse(await down.Content.ReadAsStringAsync()).RootElement.GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unconfigured.StatusCode);
        Assert.Equal("not-configured", JsonDocument.Parse(await unconfigured.Content.ReadAsStringAsync()).RootElement.GetProperty("reason").GetString());
        Assert.Empty(_r.Releases.Requests);
    }

    [Fact]
    public async Task Rights_AdminAndDiscoverRequestersOnly()
    {
        var (_, _, id) = await MovieAsync("Rights");
        _r.Releases.Lookup = Lookup(4);
        var admin = await CamelClientAsync();
        var adminId = await UserIdAsync(admin);

        // a regular user
        using (var created = await admin.PostAsJsonAsync("/Users/New", new { Name = "viewer", Password = "viewer-pw-1" }))
        {
            Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        }

        using var viewer = _f.CreateClient();
        using var auth = new HttpRequestMessage(HttpMethod.Post, "/Users/AuthenticateByName") { Content = JsonContent.Create(new { Username = "viewer", Pw = "viewer-pw-1" }) };
        auth.Headers.TryAddWithoutValidation(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader);
        using var authResponse = await viewer.SendAsync(auth);
        authResponse.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await authResponse.Content.ReadAsStringAsync()).RootElement.GetProperty("AccessToken").GetString();
        viewer.DefaultRequestHeaders.Accept.ParseAdd("application/json; profile=\"CamelCase\"");
        viewer.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader + $", Token=\"{token}\"");

        var config = _f.Services.GetRequiredService<IServerConfigurationManager>();
        var discover = config.GetConfiguration<JellyboostDiscoverConfiguration>(JellyboostDiscoverConfiguration.Key);
        var before = discover.RequestUsers.ToList();
        try
        {
            // everyone may request in Discover: the viewer may use the feature
            discover.RequestUsers = [];
            using var everyone = await viewer.GetAsync($"/Jellyboost/Releases/{id}");
            Assert.Equal(HttpStatusCode.OK, everyone.StatusCode);

            // only the admin is listed: the viewer is out, the admin (also listed) is in
            discover.RequestUsers = [adminId.ToString("N")];
            _r.Releases.Reset();
            using var denied = await viewer.GetAsync($"/Jellyboost/Releases/{id}");
            using var deniedSearch = await viewer.PostAsync($"/Jellyboost/Releases/{id}/Search", null);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, deniedSearch.StatusCode);
            Assert.Empty(_r.Releases.Requests);

            // an admin is always in, listed or not
            discover.RequestUsers = ["00000000000000000000000000000001"];
            using var adminOk = await admin.GetAsync($"/Jellyboost/Releases/{id}");
            Assert.Equal(HttpStatusCode.OK, adminOk.StatusCode);
        }
        finally
        {
            discover.RequestUsers = before;
        }
    }
}
