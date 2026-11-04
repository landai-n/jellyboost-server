using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="PlayedMark"/>.</summary>
public class PlayedMarkConfiguration : IEntityTypeConfiguration<PlayedMark>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<PlayedMark> builder)
    {
        builder.ToTable("PlayedMarks");
        builder.HasKey(e => new { e.UserId, e.ItemId });
    }
}
