using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="PruneNotice"/>.</summary>
public class PruneNoticeConfiguration : IEntityTypeConfiguration<PruneNotice>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<PruneNotice> builder)
    {
        builder.ToTable("PruneNotices");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Kind).IsRequired();
        builder.Property(e => e.Title).IsRequired();
        builder.Property(e => e.State).IsRequired();
        builder.HasIndex(e => e.State);
    }
}
