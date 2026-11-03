using Jellyboost.Data.Entities.Discover;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="DiscoverForYou"/>.</summary>
public class DiscoverForYouConfiguration : IEntityTypeConfiguration<DiscoverForYou>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DiscoverForYou> builder)
    {
        builder.ToTable("DiscoverForYou");
        builder.HasKey(e => e.Key);
    }
}
