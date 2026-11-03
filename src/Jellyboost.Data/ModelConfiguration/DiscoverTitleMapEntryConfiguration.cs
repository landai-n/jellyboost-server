using Jellyboost.Data.Entities.Discover;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="DiscoverTitleMapEntry"/>.</summary>
public class DiscoverTitleMapEntryConfiguration : IEntityTypeConfiguration<DiscoverTitleMapEntry>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DiscoverTitleMapEntry> builder)
    {
        builder.ToTable("DiscoverTitleMap");
        builder.HasKey(e => e.Key);
    }
}
