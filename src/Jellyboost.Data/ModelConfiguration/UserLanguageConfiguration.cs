using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="UserLanguage"/>.</summary>
public class UserLanguageConfiguration : IEntityTypeConfiguration<UserLanguage>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<UserLanguage> builder)
    {
        builder.ToTable("UserLanguages");
        builder.HasKey(e => e.UserId);
        builder.Property(e => e.UnderstoodLanguages).IsRequired();
    }
}
