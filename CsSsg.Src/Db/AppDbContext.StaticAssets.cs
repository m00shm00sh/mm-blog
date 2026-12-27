using Microsoft.EntityFrameworkCore;

namespace CsSsg.Src.Db;

public partial class AppDbContext
{
    private static void ConfigureStaticAssetModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<StaticAsset>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("static_assets_pkey");

            entity.ToTable("static_assets");

            entity.HasIndex(e => e.Slug, "static_assets_slug_key").IsUnique();

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuidv7()")
                .HasColumnName("id");
            entity.Property(e => e.AuthorId).HasColumnName("author_id");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.LatestContentRevisionId).HasColumnName("latest_revision_id");
            entity.Property(e => e.LatestRevisionAuthorId).HasColumnName("latest_revision_author_id");
            entity.Property(e => e.NumberOfRevisions)
                .HasDefaultValueSql("1")
                .HasColumnType("integer")
                .HasColumnName("num_revs");
            entity.Property(e => e.PVer)
                .HasDefaultValue(1)
                .IsConcurrencyToken()
                .HasColumnName("pver");
            entity.Property(e => e.Slug)
                .HasMaxLength(245)
                .HasColumnName("slug");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");

            entity.HasOne(d => d.Author).WithMany(p => p.StaticAssets)
                .HasForeignKey(d => d.AuthorId)
                .HasConstraintName("static_assets_author_id_fkey");

            entity.HasOne(d => d.LatestContentRevision).WithMany()
                .HasForeignKey(d => d.LatestContentRevisionId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("static_assets_latest_revision_id_fkey");

            entity.HasOne(d => d.LatestRevisionAuthor).WithMany(p => p.StaticLatestRevisionAuthors)
                .HasForeignKey(d => d.LatestRevisionAuthorId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("static_assets_latest_revision_author_id_fkey");
        });

        modelBuilder.Entity<StaticRevision>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("static_revisions_pkey");

            entity.ToTable("static_revisions");

            entity.HasIndex(e => e.AssetId, "static_revisions_asset_id");
            entity.HasIndex(e => e.Location, "static_revisions_location");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuidv7()")
                .HasColumnName("id");
            entity.Property(e => e.AssetId).HasColumnName("asset_id");
            entity.Property(e => e.AuthorId).HasColumnName("author_id");
            entity.Property(e => e.ContentLength).HasColumnName("content_length");
            entity.Property(e => e.ContentType)
                .HasMaxLength(255)
                .HasColumnName("content_type");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.Location)
                .HasMaxLength(255)
                .HasColumnName("location");
            entity.Property(e => e.RevisionNumber)
                .HasDefaultValue(1)
                .HasColumnType("integer")
                .HasColumnName("rev_num");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");

            entity.HasOne(d => d.Asset).WithMany(p => p.ContentRevisions)
                .HasForeignKey(d => d.AssetId)
                .HasConstraintName("static_revisions_asset_id_fkey");

            entity.HasOne(d => d.Author).WithMany(p => p.StaticRevisions)
                .HasForeignKey(d => d.AuthorId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("static_revisions_author_id_fkey");
        });
    }
}
