using System.Net;
using System.Text;
using System.Text.Json;
using Jellyboost.Abstractions;
using Jellyboost.Archive.Arr;
using Jellyboost.Releases;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyboost.Releases.Tests;

/// <summary>A fake arr-releases that mirrors service/arr_releases/api.py: bearer check, JSON routes, error bodies.</summary>
public sealed class FakeReleasesHandler : HttpMessageHandler
{
    public const string Token = "s3cret-token";

    private readonly object _gate = new();
    private readonly List<(HttpMethod Method, string Path, string? Auth, string Body)> _requests = [];

    public IReadOnlyList<(HttpMethod Method, string Path, string? Auth, string Body)> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    public Func<string, JsonElement, (HttpStatusCode, string)>? Handler { get; set; }

    public Exception? Throw { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var auth = request.Headers.Authorization?.ToString();
        lock (_gate)
        {
            _requests.Add((request.Method, request.RequestUri!.AbsolutePath, auth, body));
        }

        if (Throw is not null)
        {
            throw Throw;
        }

        if (auth != "Bearer " + Token)
        {
            return Reply(HttpStatusCode.Unauthorized, """{"error":"unauthorized"}""");
        }

        var json = string.IsNullOrEmpty(body) ? default : JsonDocument.Parse(body).RootElement;
        var (status, text) = Handler?.Invoke(request.Method.Method + " " + request.RequestUri.AbsolutePath, json) ?? (HttpStatusCode.NotFound, """{"error":"not found"}""");
        return Reply(status, text);
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string text)
        => new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
}

public sealed class FakeHttpFactory : IHttpClientFactory
{
    private readonly HttpMessageHandler _handler;

    public FakeHttpFactory(HttpMessageHandler handler) => _handler = handler;

    public HttpClient CreateClient(string name) => new(_handler, false);
}

public sealed class FixedConnection : IReleasesConnectionProvider
{
    public ReleasesConnection? Connection { get; set; } = new(new Uri("http://releases.test/"), FakeReleasesHandler.Token);

    public ReleasesConnection? Get() => Connection;
}

public sealed class FakeFiles : IReleasesFileSource
{
    public IReadOnlyList<ReleasesFile>? Files { get; set; }

    public IReadOnlyList<ReleasesFile>? Resolve(Guid itemId) => Files;
}

public sealed class FakeRights : IDiscoverRequestRights
{
    public HashSet<Guid> Allowed { get; } = [];

    public bool CanRequest(Guid userId) => Allowed.Contains(userId);
}

public static class Make
{
    public static ReleasesClient Client(FakeReleasesHandler handler, FixedConnection? connection = null)
        => new(new FakeHttpFactory(handler), connection ?? new FixedConnection(), NullLogger<ReleasesClient>.Instance);

    public static string Item(string app, int id, int? tier, int? effective, string? walk = null, string lang = "English")
        => $$"""{"app":"{{app}}","id":{{id}},"title":"T{{id}}","originalLanguage":"{{lang}}","tier":{{tier?.ToString() ?? "null"}},"effectiveTier":{{effective?.ToString() ?? "null"}},"dub":{"status":"yes"},"walk":{{walk ?? "null"}}}""";

    public static string Walk(int id, string status) => $$"""{"id":{{id}},"status":{{"\"" + status + "\""}},"startTier":4,"currentTier":4,"progress":12.5,"message":"m"}""";

    public static ArrSnapshot Snapshot(string stsPath, string app, int id, int tier)
    {
        var raw = JsonSerializer.Deserialize<JsonElement>(Item(app, id, tier, tier));
        return new ArrSnapshot { Captured = true, CreatedAt = DateTimeOffset.UnixEpoch, Tiers = [new ArrTier(stsPath, tier.ToString(), "T" + tier, tier.ToString(), "T" + tier, app, id, raw)] };
    }
}

public sealed class FakeLocal : Dictionary<string, ReleasesItem>, ILocalTierSource
{
    public List<string> Asked { get; } = [];

    public Task<ReleasesItem?> MeasureAsync(ReleasesFile file, CancellationToken ct)
    {
        Asked.Add(file.StsPath);
        return Task.FromResult(TryGetValue(file.StsPath, out var item) ? item : null);
    }
}

public sealed class FakePreparation : IReleasesPreparation
{
    public string Phase { get; set; } = "restoring";

    public HashSet<Guid> Pending { get; } = [];

    public List<(Guid Item, Guid? User)> Begun { get; } = [];

    public List<Guid> Cancelled { get; } = [];

    public PreparationState? Get(Guid itemId) => Pending.Contains(itemId) ? new PreparationState(Phase) : null;

    public Task<bool> BeginAsync(Guid itemId, IReadOnlyList<ReleasesFile> files, Guid? userId, CancellationToken ct)
    {
        Begun.Add((itemId, userId));
        return Task.FromResult(Pending.Add(itemId));
    }

    public Task<bool> CancelAsync(Guid itemId, CancellationToken ct)
    {
        Cancelled.Add(itemId);
        return Task.FromResult(Pending.Remove(itemId));
    }
}
