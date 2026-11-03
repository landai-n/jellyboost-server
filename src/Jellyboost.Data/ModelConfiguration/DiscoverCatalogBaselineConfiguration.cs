using Jellyboost.Data.Entities.Discover;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="DiscoverCatalogBaseline"/>.</summary>
public class DiscoverCatalogBaselineConfiguration : IEntityTypeConfiguration<DiscoverCatalogBaseline>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DiscoverCatalogBaseline> builder)
    {
        builder.ToTable("DiscoverCatalogBaselines");
        builder.HasKey(e => e.Key);
    }
}
