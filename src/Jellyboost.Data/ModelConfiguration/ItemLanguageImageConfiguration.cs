using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="ItemLanguageImage"/>.</summary>
public class ItemLanguageImageConfiguration : IEntityTypeConfiguration<ItemLanguageImage>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ItemLanguageImage> builder)
    {
        builder.ToTable("ItemLanguageImages");
        builder.HasKey(e => new { e.ItemId, e.Language, e.ImageType });
        builder.Property(e => e.Language).IsRequired();
    }
}
