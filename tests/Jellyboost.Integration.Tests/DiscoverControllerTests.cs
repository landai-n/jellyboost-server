using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Languages;
using Jellyfin.Server.Integration.Tests;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyboost.Integration.Tests;

public sealed class DiscoverControllerTests : IClassFixture<JellyfinApplicationFactory>
{
    private static readonly SemaphoreSlim Startup = new(1, 1);
    private static string? _token;

    private readonly JellyfinApplicationFactory _factory;

    public DiscoverControllerTests(JellyfinApplicationFactory factory)
    {
        _factory = factory;
    }

    private async Task<HttpClient> AuthenticatedClientAsync()
    {
        var client = _factory.CreateClient();
        await Startup.WaitAsync();
        try
        {
            _token ??= await AuthHelper.CompleteStartupAsync(client);
        }
        finally
        {
            Startup.Release();
        }

        client.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader + $", Token=\"{_token}\"");
        return client;
    }

    [Theory]
    [InlineData("/Jellyboost/Discover/Rows")]
    [InlineData("/Jellyboost/Discover/Live")]
    [InlineData("/Jellyboost/Discover/Search?query=derry")]
    [InlineData("/Jellyboost/Discover/Config/Effective")]
    public async Task Get_WithoutAuth_ReturnsUnauthorized(string url)
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(url);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task OldPluginRouteAndScriptAreGone()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/Discoverr/Script");

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Rows_WithAuth_IsRoutableAndDoesNotFailWhenUnconfigured()
    {
        using var client = await AuthenticatedClientAsync();

        using var response = await client.GetAsync("/Jellyboost/Discover/Rows");

        Assert.True((int)response.StatusCode < 500, "status " + (int)response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Array, json.RootElement.GetProperty("rows").ValueKind);
        Assert.Equal("FR", json.RootElement.GetProperty("region").GetString());

        // Live is the HTTP fallback of the WebSocket push
        using var live = await client.GetAsync("/Jellyboost/Discover/Live");
        Assert.True((int)live.StatusCode < 500, "live status " + (int)live.StatusCode);
    }

    [Fact]
    public async Task Settings_AreServedThroughTheNamedConfigurationEndpoint()
    {
        using var client = await AuthenticatedClientAsync();

        using var get = await client.GetAsync("/System/Configuration/jellyboost-discover");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var json = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        Assert.Equal("https://api.themoviedb.org/3", json.RootElement.GetProperty("TmdbBaseUrl").GetString());

        using var effective = await client.GetAsync("/Jellyboost/Discover/Config/Effective");
        Assert.Equal(HttpStatusCode.OK, effective.StatusCode);
    }

    [Fact]
    public async Task Discover_ReadsEachUsersLanguageFromTheLanguagesStore()
    {
        // Discover registers a null default before the base services; Languages registers the store after them and must win
        var languages = _factory.Services.GetRequiredService<IUserMetadataLanguage>();
        var store = _factory.Services.GetRequiredService<UserLanguageStore>();
        Assert.Same(store, languages);

        var user = Guid.NewGuid();
        await store.SetAsync(user, "pt_br", [], CancellationToken.None);
        try
        {
            Assert.Equal("pt-BR", languages.GetMetadataLanguage(user));
            Assert.Null(languages.GetMetadataLanguage(Guid.NewGuid()));
        }
        finally
        {
            await store.SetAsync(user, null, [], CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("\"0,1000\"")]
    [InlineData("null")] // jellyfin-web sends Start without data
    public async Task LiveWebSocket_PushesLiveInfoToSubscribers(string startData)
    {
        using var http = await AuthenticatedClientAsync();
        var server = _factory.Server;
        using var socket = await server.CreateWebSocketClient().ConnectAsync(
            new UriBuilder(server.BaseAddress) { Scheme = "ws", Path = "websocket", Query = "api_key=" + _token }.Uri,
            CancellationToken.None);

        var start = Encoding.UTF8.GetBytes("{\"MessageType\":\"JellyboostDiscoverLiveStart\",\"Data\":" + startData + "}");
        await socket.SendAsync(start, WebSocketMessageType.Text, true, CancellationToken.None);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            Assert.NotEqual(WebSocketMessageType.Close, result.MessageType);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
            if (json.RootElement.GetProperty("MessageType").GetString() != "JellyboostDiscoverLive")
            {
                continue; // ForceKeepAlive and friends
            }

            var data = json.RootElement.GetProperty("Data");
            Assert.Equal(JsonValueKind.Array, data.GetProperty("downloads").ValueKind);
            Assert.Equal(JsonValueKind.Array, data.GetProperty("requests").ValueKind);
            Assert.Equal(JsonValueKind.Object, data.GetProperty("statuses").ValueKind);
            break;
        }

        var stop = Encoding.UTF8.GetBytes("{\"MessageType\":\"JellyboostDiscoverLiveStop\"}");
        await socket.SendAsync(stop, WebSocketMessageType.Text, true, CancellationToken.None);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);

        // let the server see the close before the factory is torn down
        while (socket.State != WebSocketState.Closed && !timeout.IsCancellationRequested)
        {
            await Task.Delay(50);
        }
    }
}
