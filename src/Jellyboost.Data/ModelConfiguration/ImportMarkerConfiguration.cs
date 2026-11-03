using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="ImportMarker"/>.</summary>
public class ImportMarkerConfiguration : IEntityTypeConfiguration<ImportMarker>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ImportMarker> builder)
    {
        builder.ToTable("ImportMarkers");
        builder.HasKey(e => e.Key);
    }
}
