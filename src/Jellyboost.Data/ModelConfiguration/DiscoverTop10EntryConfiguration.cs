using Jellyboost.Data.Entities.Discover;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="DiscoverTop10Entry"/>.</summary>
public class DiscoverTop10EntryConfiguration : IEntityTypeConfiguration<DiscoverTop10Entry>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DiscoverTop10Entry> builder)
    {
        builder.ToTable("DiscoverTop10Entries");
        builder.HasKey(e => e.Position);
        builder.Property(e => e.Position).ValueGeneratedNever();
    }
}
