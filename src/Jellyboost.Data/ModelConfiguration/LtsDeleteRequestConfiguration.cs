using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="LtsDeleteRequest"/>.</summary>
public class LtsDeleteRequestConfiguration : IEntityTypeConfiguration<LtsDeleteRequest>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<LtsDeleteRequest> builder)
    {
        builder.ToTable("LtsDeleteRequests");
        builder.HasKey(e => e.Id);
    }
}
