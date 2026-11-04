using Jellyboost.Abstractions;
using Jellyboost.Discover.Feeds;

namespace Jellyboost.Discover;

/// <summary>Discover's rule for who may request, offered to the other Jellyboost features (<see cref="IDiscoverRequestRights"/>).</summary>
public sealed class DiscoverRequestRights : IDiscoverRequestRights
{
    private readonly FeedService _feeds;

    /// <summary>Initializes a new instance of the <see cref="DiscoverRequestRights"/> class.</summary>
    /// <param name="feeds">The feed service, which knows the request users of the settings.</param>
    public DiscoverRequestRights(FeedService feeds)
    {
        _feeds = feeds;
    }

    /// <inheritdoc />
    public bool CanRequest(Guid userId) => _feeds.CanRequest(userId.ToString("N"));
}
