using Jellyboost.Data.Entities.Discover;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="DiscoverRequest"/>.</summary>
public class DiscoverRequestConfiguration : IEntityTypeConfiguration<DiscoverRequest>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DiscoverRequest> builder)
    {
        builder.ToTable("DiscoverRequests");
        builder.HasKey(e => e.Key);
    }
}
