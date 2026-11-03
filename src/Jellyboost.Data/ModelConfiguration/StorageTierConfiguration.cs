using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="StorageTier"/>.</summary>
public class StorageTierConfiguration : IEntityTypeConfiguration<StorageTier>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<StorageTier> builder)
    {
        builder.ToTable("StorageTier");
        builder.HasKey(e => e.FileId);
        builder.Ignore(e => e.ServedFromLts);
        builder.HasIndex(e => e.StsPath);
        builder.HasIndex(e => e.LtsPath);
        builder.HasIndex(e => e.SeriesId);
        builder.HasIndex(e => e.SeasonId);
    }
}
