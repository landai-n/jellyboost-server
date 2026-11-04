using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="ItemTranslation"/>.</summary>
public class ItemTranslationConfiguration : IEntityTypeConfiguration<ItemTranslation>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ItemTranslation> builder)
    {
        builder.ToTable("ItemTranslations");
        builder.HasKey(e => new { e.ItemId, e.Language });
        builder.Property(e => e.Language).IsRequired();
        builder.HasIndex(e => new { e.Language, e.CleanName });
    }
}
