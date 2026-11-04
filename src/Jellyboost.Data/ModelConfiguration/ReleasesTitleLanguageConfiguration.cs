using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="ReleasesTitleLanguage"/>.</summary>
public class ReleasesTitleLanguageConfiguration : IEntityTypeConfiguration<ReleasesTitleLanguage>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ReleasesTitleLanguage> builder)
    {
        builder.ToTable("ReleasesTitleLanguages");
        builder.HasKey(e => e.Key);
        builder.Property(e => e.Language).IsRequired();
    }
}
