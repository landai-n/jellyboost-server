using Jellyboost.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyboost.Data.ModelConfiguration;

/// <summary>Model of <see cref="ArchiveJob"/>.</summary>
public class ArchiveJobConfiguration : IEntityTypeConfiguration<ArchiveJob>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ArchiveJob> builder)
    {
        builder.ToTable("ArchiveJobs");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.FileId);
        builder.HasIndex(e => new { e.State, e.Priority });
        builder.HasIndex(e => e.GroupId);
    }
}
