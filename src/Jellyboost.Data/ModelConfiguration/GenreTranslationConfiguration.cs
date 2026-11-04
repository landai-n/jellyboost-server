using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="GenreTranslation"/>.</summary>
public class GenreTranslationConfiguration : IEntityTypeConfiguration<GenreTranslation>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<GenreTranslation> builder)
    {
        builder.ToTable("GenreTranslations");
        builder.HasKey(e => new { e.MediaType, e.TmdbId, e.Language });
        builder.Property(e => e.MediaType).IsRequired();
        builder.Property(e => e.Language).IsRequired();
        builder.Property(e => e.Name).IsRequired();
    }
}
