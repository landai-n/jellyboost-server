using Jellyboost.Abstractions;
using Jellyboost.Archive.Grab;
using Jellyboost.Grab;
using Jellyboost.Grab.Tests;
using Jellyboost.Releases;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyboost.Releases.Tests;

/// <summary>A connection tests can switch off.</summary>
public sealed class FixedConnection : IGrabConnectionProvider
{
    public GrabConnection? Connection { get; set; } = new(FakeGrab.Url, FakeGrab.Token);

    public GrabConnection? Get() => Connection;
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
    public static GrabClient Grab(FakeGrab fake, FixedConnection? connection = null)
        => new(fake, connection ?? new FixedConnection(), NullLogger<GrabClient>.Instance);

    public static GrabReleasesClient Client(FakeGrab fake, FixedConnection? connection = null)
        => new(Grab(fake, connection), NullLogger<GrabReleasesClient>.Instance);

    public static ReleasesService Service(FakeGrab fake, FakeFiles files, FixedConnection? connection = null, ILocalTierSource? local = null, IReleasesPreparation? preparation = null)
    {
        var conn = connection ?? new FixedConnection();
        return new ReleasesService(Client(fake, conn), files, Grab(fake, conn), local, preparation);
    }

    /// <summary>An upgrade download of the title (and episodes).</summary>
    public static GrabDownload Upgrade(int id, int titleId, string state = "downloading", double progress = 12.5, params int[] episodes)
        => new() { Id = id, TitleId = titleId, EpisodeIds = [.. episodes], Purpose = "upgrade", State = state, Progress = progress, Title = "Release.1080p", ExpectedTierLabel = "T1" };

    /// <summary>A snapshot that remembers the tier of one archived file.</summary>
    public static GrabSnapshot Snapshot(string stsPath, string kind, int fileId, int tier)
        => new()
        {
            Captured = true,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Title = new GrabTitleSnapshot(1, kind, 603, "A", true, [], []),
            Tiers = [new GrabTier(stsPath, tier, "T" + tier, 1, null, fileId, null)],
        };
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
