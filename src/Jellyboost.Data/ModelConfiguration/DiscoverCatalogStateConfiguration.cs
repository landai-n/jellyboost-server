using Jellyboost.Data.Entities.Discover;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="DiscoverCatalogState"/>.</summary>
public class DiscoverCatalogStateConfiguration : IEntityTypeConfiguration<DiscoverCatalogState>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DiscoverCatalogState> builder)
    {
        builder.ToTable("DiscoverCatalogState");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
    }
}
