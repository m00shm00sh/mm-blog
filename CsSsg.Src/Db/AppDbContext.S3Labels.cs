using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Storage;

namespace CsSsg.Src.Db;

public partial class AppDbContext
{
    private static void ConfigureS3LabelModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<S3Label>(entity =>
        {
            entity.HasKey(e => e.Label).HasName("s3_labels_pkey");

            entity.ToTable("s3_labels");

            entity.Property(e => e.Label)
                .HasMaxLength(RepositoryConstants.S3_LABEL_MAXLEN)
                .HasColumnName("label");
            entity.Property(e => e.Region)
                .HasMaxLength(64)
                .HasColumnName("region");
            entity.Property(e => e.Bucket)
                .HasMaxLength(255)
                .HasColumnName("bucket");
            entity.Property(e => e.ServiceUrl)
                .HasMaxLength(512)
                .HasColumnName("service_url");
            entity.Property(e => e.Prefix)
                .HasMaxLength(255)
                .HasDefaultValue("media")
                .HasColumnName("prefix");
        });
    }
}
