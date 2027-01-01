using Microsoft.EntityFrameworkCore;

namespace CsSsg.Src.Db;

public partial class AppDbContext
{
    private static void ConfigureMediaModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MediaRevision>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("media_revisions_pkey");

            entity.ToTable("media_revisions");

            entity.HasIndex(e => e.MediaId, "media_revisions_mid");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuidv7()")
                .HasColumnName("id");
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
            entity.Property(e => e.MediaId).HasColumnName("media_id");
            entity.Property(e => e.RevisionNumber)
                .HasDefaultValue("1")
                .HasColumnType("integer")
                .HasColumnName("rev_num");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");

            entity.HasOne(d => d.Author).WithMany(p => p.MediaRevisions)
                .HasForeignKey(d => d.AuthorId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("media_revisions_author_id_fkey");

            entity.HasOne(d => d.Media).WithMany(p => p.ContentRevisions)
                .HasForeignKey(d => d.MediaId)
                .HasConstraintName("media_revisions_media_id_fkey");
        });

        modelBuilder.Entity<MediaTag>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("media_role_groups_pkey");

            entity.ToTable("media_tags");

            entity.HasIndex(e => e.MediaId, "media_tag_mid");

            entity.HasIndex(e => e.Tag, "media_tag_tag");

            entity.HasUuidV7Id(e => e.Id);
            entity.HasCreatedAt(e => e.CreatedAt);
            entity.Property(e => e.MediaId).HasColumnName("media_id");
            entity.HasTag(e => e.Tag);
            entity.HasUpdatedAt(e => e.UpdatedAt);

            entity.HasOne(d => d.Media).WithMany(p => p.Tags)
                .HasForeignKey(d => d.MediaId)
                .HasConstraintName("media_role_groups_media_id_fkey");
        });

        modelBuilder.Entity<MediaTagHistory>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("media_tag_history_pkey");

            entity.ToTable("media_tag_history");

            entity.HasIndex(e => e.AuthorId, "media_tag_history_authorid");

            entity.HasIndex(e => e.MediaId, "media_tag_history_mediaid");

            entity.HasUuidV7Id(e => e.Id);
            entity.Property(e => e.AuthorId).HasColumnName("author_id");
            entity.HasCreatedAt(e => e.CreatedAt);
            entity.Property(e => e.MediaId).HasColumnName("media_id");
            entity.HasRevisionNumber(e => e.RevisionNumber);
            entity.HasUpdatedAt(e => e.UpdatedAt);

            entity.HasOne(d => d.Author).WithMany(p => p.MediaTagHistories)
                .HasForeignKey(d => d.AuthorId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("media_tag_history_author_id_fkey");

            entity.HasOne(d => d.Media).WithMany(p => p.TagHistories)
                .HasForeignKey(d => d.MediaId)
                .HasConstraintName("media_tag_history_media_id_fkey");
        });

        modelBuilder.Entity<MediaTagHistoryItem>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("media_tag_history_items_pkey");

            entity.ToTable("media_tag_history_items");

            entity.HasIndex(e => e.Hist, "media_tag_history_item_hist");

            entity.HasUuidV7Id(e => e.Id);
            entity.Property(e => e.Hist).HasColumnName("hist");
            entity.HasTag(e => e.Tag);
            entity.Property(e => e.Type).HasColumnName("type");

            entity.HasOne(d => d.HistNavigation).WithMany(p => p.Items)
                .HasForeignKey(d => d.Hist)
                .HasConstraintName("media_tag_history_items_hist_fkey");
        });

        modelBuilder.Entity<Medium>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("media_pkey");

            entity.ToTable("media");

            entity.HasIndex(e => e.AuthorId, "media_author_id");
            entity.HasIndex(e => e.Slug, "media_slug_key").IsUnique();

            entity.HasUuidV7Id(e => e.Id);
            entity.Property(e => e.AuthorId).HasColumnName("author_id");
            entity.HasCreatedAt(e => e.CreatedAt);
            entity.Property(e => e.LatestRevisionAuthorId).HasColumnName("latest_revision_author_id");
            entity.Property(e => e.LatestContentRevisionId).HasColumnName("latest_revision_id");
            entity.Property(e => e.NumberOfRevisions)
                .HasDefaultValueSql("1")
                .HasColumnType("integer")
                .HasColumnName("num_revs");
            entity.ToTable(t =>
                t.HasCheckConstraint("media_num_revs_check", "num_revs > 0"));
            entity.HasPVer(e => e.PVer);
            entity.HasRowVersion(e => e.RowVersion);
            entity.HasSlug(e => e.Slug, 245);
            entity.HasUpdatedAt(e => e.UpdatedAt);

            entity.HasOne(d => d.Author).WithMany(p => p.MediumAuthors)
                .HasForeignKey(d => d.AuthorId)
                .HasConstraintName("media_author_id_fkey");

            entity.HasOne(d => d.LatestRevisionAuthor).WithMany(p => p.MediumLatestRevisionAuthors)
                .HasForeignKey(d => d.LatestRevisionAuthorId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("media_latest_revision_author_id_fkey");

            entity.HasOne(d => d.LatestContentRevision).WithMany(p => p.MediaNavigation)
                .HasForeignKey(d => d.LatestContentRevisionId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("media_latest_revision_id_fkey");
        });
    }
}
