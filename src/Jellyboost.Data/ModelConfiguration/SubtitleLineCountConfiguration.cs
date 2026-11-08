using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="SubtitleLineCount"/>.</summary>
public class SubtitleLineCountConfiguration : IEntityTypeConfiguration<SubtitleLineCount>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SubtitleLineCount> builder)
    {
        builder.ToTable("SubtitleLineCounts");
        builder.HasKey(e => new { e.ItemId, e.StreamIndex });
    }
}
