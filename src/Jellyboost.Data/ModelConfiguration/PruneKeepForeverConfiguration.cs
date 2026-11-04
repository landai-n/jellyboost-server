using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="PruneKeepForever"/>.</summary>
public class PruneKeepForeverConfiguration : IEntityTypeConfiguration<PruneKeepForever>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<PruneKeepForever> builder)
    {
        builder.ToTable("PruneKeepForever");
        builder.HasKey(e => e.ItemId);
        builder.Property(e => e.Kind).IsRequired();
        builder.Property(e => e.Title).IsRequired();
    }
}
