using Jellyboost.Data.Entities.Discover;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="DiscoverTop10"/>.</summary>
public class DiscoverTop10Configuration : IEntityTypeConfiguration<DiscoverTop10>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DiscoverTop10> builder)
    {
        builder.ToTable("DiscoverTop10");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
    }
}
