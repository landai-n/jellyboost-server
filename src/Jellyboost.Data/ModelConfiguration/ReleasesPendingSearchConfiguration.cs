using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="ReleasesPendingSearch"/>.</summary>
public class ReleasesPendingSearchConfiguration : IEntityTypeConfiguration<ReleasesPendingSearch>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ReleasesPendingSearch> builder)
    {
        builder.ToTable("ReleasesPendingSearches");
        builder.HasKey(e => e.ItemId);
        builder.Property(e => e.Phase).IsRequired();
        builder.Property(e => e.JobIds).IsRequired();
    }
}
