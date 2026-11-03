using Jellyboost.Data.Entities.Discover;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="DiscoverCatalogSeen"/>.</summary>
public class DiscoverCatalogSeenConfiguration : IEntityTypeConfiguration<DiscoverCatalogSeen>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DiscoverCatalogSeen> builder)
    {
        builder.ToTable("DiscoverCatalogSeen");
        builder.HasKey(e => new { e.Key, e.TmdbId });
    }
}
