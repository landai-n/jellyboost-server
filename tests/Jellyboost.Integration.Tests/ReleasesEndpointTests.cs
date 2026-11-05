using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Jellyboost.Archive;
using Jellyboost.Archive.Grab;
using Jellyboost.Data.Entities;
using Jellyboost.Discover.Configuration;
using Jellyboost.Grab;
using Jellyboost.Grab.Tests;
using Jellyboost.Releases;
using Jellyfin.Server.Integration.Tests;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>The archive test server with jellyboost-grab replaced by <see cref="FakeGrab"/>.</summary>
public sealed class ReleasesFactory : ArchiveFactory
{
    public ReleasesFactory()
    {
    }

    internal ReleasesFactory(ArchiveFactoryOptions options)
        : base(options)
    {
    }

    /// <summary>Gets the jellyboost-grab service, answering over HTTP like the real one.</summary>
    public FakeGrab Fake { get; } = new();

    /// <summary>Gets the timing of the preparation worker: quick, so the tests do not wait for the production delays.</summary>
    public ReleasesPreparationOptions Preparation { get; } = new()
    {
        Tick = TimeSpan.FromMilliseconds(100),
        PollInitial = TimeSpan.FromMilliseconds(50),
        PollMax = TimeSpan.FromMilliseconds(200),
        RescanGap = TimeSpan.FromMilliseconds(100),
        GrabTimeout = TimeSpan.FromSeconds(60),
    };

    public bool Configured { get; set; } = true;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IGrabConnectionProvider>(new TestConnection(this));
            services.AddSingleton(Preparation);
            services.AddHttpClient(GrabClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Fake);
        });
    }

    private sealed class TestConnection : IGrabConnectionProvider
    {
        private readonly ReleasesFactory _factory;

        public TestConnection(ReleasesFactory factory) => _factory = factory;

        public GrabConnection? Get() => _factory.Configured ? new GrabConnection(FakeGrab.Url, FakeGrab.Token) : null;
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
        _r.Fake.Down = false;
        _r.Fake.SearchOutcome = "downloading";
        _r.Configured = true;
        _f.Disk.FreeBytes = null;
    }

    /// <summary>jellyboost-grab knows the movie at this path, at this tier.</summary>
    private void Known(string path, int tier)
    {
        _r.Fake.Titles.Clear();
        _r.Fake.Files.Clear();
        _r.Fake.AddMovie(5, 9000, "M", path: path, tier: tier);
    }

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
        var snapshot = new GrabSnapshot
        {
            Captured = true,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Title = new GrabTitleSnapshot(5, "movie", 9000, "Archived", true, [], []),
            Tiers = [new GrabTier(file, 4, "T4", 5, null, 500, JsonSerializer.Deserialize<JsonElement>("""{"title":"Archived"}"""))],
        };
        await Inventory.MutateAsync(row.FileId, r => r.ArrSnapshot = GrabSnapshotJson.Serialize(snapshot), CancellationToken.None);
        _r.Fake.Titles.Clear(); // jellyboost-grab does not know the missing file: only the snapshot is left
        _r.Fake.Files.Clear();
        _r.Fake.Reset();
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
        var requests = _r.Fake.Requests;
        Assert.NotEmpty(requests);
        Assert.All(requests, r =>
        {
            Assert.Equal("Bearer " + FakeGrab.Token, r.Auth);
            Assert.Contains(file.Replace("\\", "\\\\", StringComparison.Ordinal), r.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(_f.Lts, r.Body, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(FakeGrab.Token, text, StringComparison.Ordinal);
        Assert.Empty(_f.Log.LtsHits);
        atime.AssertUntouched();
    }

    [Fact]
    public async Task Search_OfAnArchivedMovie_RestoresItFirst_ThenSearchesOnTheStsPath()
    {
        var (lib, file, id) = await MovieAsync("Upgrade");
        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(file, lib, [id]), CancellationToken.None);
        Known(file, 4);
        _r.Fake.Reset();
        var client = await CamelClientAsync();

        using var response = await client.PostAsync($"/Jellyboost/Releases/{id}/Search", null);

        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(text);
        Assert.Equal(1, json.RootElement.GetProperty("started").GetInt32());
        Assert.Equal("restoring", Phase(json.RootElement.GetProperty("item")));
        await UntilAsync(() => _r.Fake.Requests.Any(r => r.Route == "POST /titles/5/search"), "the search to start");
        Assert.False(Inventory.IsArchivedItem(id));
        Assert.True(File.Exists(file));
        var search = Assert.Single(_r.Fake.Requests, r => r.Route == "POST /titles/5/search");
        Assert.Equal("""{"download":true}""", search.Body); // an upgrade
        Assert.Contains(_r.Fake.Requests, r => r.Path == "/lookup" && r.Body.Contains(Path.GetFileName(file), StringComparison.Ordinal));
        Assert.All(_r.Fake.Requests, r => Assert.DoesNotContain(row.LtsPath, r.Body, StringComparison.Ordinal));
        Assert.All(_r.Fake.Requests, r => Assert.DoesNotContain(_f.Lts, r.Body, StringComparison.Ordinal));
        await UntilAsync(async () => Phase(await GetJsonAsync(client, id)) is null, "the pending search to be gone");
    }

    [Fact]
    public async Task Search_AtBestTier_IsAConflict_AndUnknownItemIsNotFound()
    {
        var (_, file, id) = await MovieAsync("Best");
        Known(file, 1);
        var client = await CamelClientAsync();

        using var best = await client.PostAsync($"/Jellyboost/Releases/{id}/Search", null);
        using var missing = await client.GetAsync($"/Jellyboost/Releases/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Conflict, best.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task JellyboostGrabDownOrNotConfigured_Is503_WithAReason()
    {
        var (_, _, id) = await MovieAsync("Down");
        var client = await CamelClientAsync();

        _r.Fake.Down = true;
        using var down = await client.GetAsync($"/Jellyboost/Releases/{id}");
        _r.Fake.Down = false;
        _r.Configured = false;
        _r.Fake.Reset();
        using var unconfigured = await client.GetAsync($"/Jellyboost/Releases/{id}");
        _r.Configured = true;

        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        Assert.Equal("unreachable", JsonDocument.Parse(await down.Content.ReadAsStringAsync()).RootElement.GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unconfigured.StatusCode);
        Assert.Equal("not-configured", JsonDocument.Parse(await unconfigured.Content.ReadAsStringAsync()).RootElement.GetProperty("reason").GetString());
        Assert.Empty(_r.Fake.Requests);
    }

    [Fact]
    public async Task Rights_AdminAndDiscoverRequestersOnly()
    {
        var (_, file, id) = await MovieAsync("Rights");
        Known(file, 4);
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
            _r.Fake.Reset();
            using var denied = await viewer.GetAsync($"/Jellyboost/Releases/{id}");
            using var deniedSearch = await viewer.PostAsync($"/Jellyboost/Releases/{id}/Search", null);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, deniedSearch.StatusCode);
            Assert.Empty(_r.Fake.Requests);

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
