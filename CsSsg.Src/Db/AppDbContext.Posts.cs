using Microsoft.EntityFrameworkCore;

namespace CsSsg.Src.Db;

public partial class AppDbContext
{
    private static void ConfigurePostModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Post>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("posts_pkey");

            entity.ToTable("posts");

            entity.HasIndex(e => e.AuthorId, "posts_author_id");
            entity.HasIndex(e => e.Slug, "posts_slug_key").IsUnique();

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
                t.HasCheckConstraint("posts_num_revs_check", "num_revs > 0"));
            entity.HasPVer(e => e.PVer);
            entity.HasRowVersion(e => e.RowVersion);
            entity.HasSlug(e => e.Slug, 250);
            entity.HasUpdatedAt(e => e.UpdatedAt);

            entity.HasOne(d => d.Author).WithMany(p => p.PostAuthors)
                .HasForeignKey(d => d.AuthorId)
                .HasConstraintName("posts_author_id_fkey");

            entity.HasOne(d => d.LatestRevisionAuthor).WithMany(p => p.PostLatestRevisionAuthors)
                .HasForeignKey(d => d.LatestRevisionAuthorId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("posts_latest_revision_author_id_fkey");

            entity.HasOne(d => d.LatestContentRevision).WithMany(p => p.Posts)
                .HasForeignKey(d => d.LatestContentRevisionId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("posts_latest_revision_id_fkey");
        });

        modelBuilder.Entity<PostRevision>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("post_revisions_pkey");

            entity.ToTable("post_revisions");

            entity.HasIndex(e => e.PostId, "post_revisions_pid");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuidv7()")
                .HasColumnName("id");
            entity.Property(e => e.AuthorId).HasColumnName("author_id");
            entity.Property(e => e.Contents).HasColumnName("contents");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.DisplayTitle)
                .HasMaxLength(250)
                .HasColumnName("display_title");
            entity.Property(e => e.PostId).HasColumnName("post_id");
            entity.Property(e => e.RevisionNumber)
                .HasDefaultValue("1")
                .HasColumnType("integer")
                .HasColumnName("rev_num");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");

            entity.HasOne(d => d.Author).WithMany(p => p.PostRevisions)
                .HasForeignKey(d => d.AuthorId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("post_revisions_author_id_fkey");

            entity.HasOne(d => d.Post).WithMany(p => p.ContentRevisions)
                .HasForeignKey(d => d.PostId)
                .HasConstraintName("post_revisions_post_id_fkey");
        });

        modelBuilder.Entity<PostTag>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("post_role_groups_pkey");

            entity.ToTable("post_tags");

            entity.HasIndex(e => new { e.PostId, e.Tag }, "post_role_groups_tags").IsUnique();

            entity.HasIndex(e => e.PostId, "post_rolegroup_pid");

            entity.HasIndex(e => e.Tag, "post_rolegroup_tag");

            entity.HasUuidV7Id(e => e.Id);
            entity.HasCreatedAt(e => e.CreatedAt);
            entity.Property(e => e.PostId).HasColumnName("post_id");
            entity.HasTag(e => e.Tag);
            entity.HasUpdatedAt(e => e.UpdatedAt);

            entity.HasOne(d => d.Post).WithMany(p => p.Tags)
                .HasForeignKey(d => d.PostId)
                .HasConstraintName("post_role_groups_post_id_fkey");
        });

        modelBuilder.Entity<PostTagHistory>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("post_tag_history_pkey");

            entity.ToTable("post_tag_history");

            entity.HasIndex(e => e.AuthorId, "post_tag_history_authorid");

            entity.HasIndex(e => e.PostId, "post_tag_history_postid");

            entity.HasUuidV7Id(e => e.Id);
            entity.Property(e => e.AuthorId).HasColumnName("author_id");
            entity.HasCreatedAt(e => e.CreatedAt);
            entity.Property(e => e.PostId).HasColumnName("post_id");
            entity.HasRevisionNumber(e => e.RevisionNumber);
            entity.HasUpdatedAt(e => e.UpdatedAt);

            entity.HasOne(d => d.Author).WithMany(p => p.PostTagHistories)
                .HasForeignKey(d => d.AuthorId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("post_tag_history_author_id_fkey");

            entity.HasOne(d => d.Post).WithMany(p => p.TagHistories)
                .HasForeignKey(d => d.PostId)
                .HasConstraintName("post_tag_history_post_id_fkey");
        });

        modelBuilder.Entity<PostTagHistoryItem>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("post_tag_history_items_pkey");

            entity.ToTable("post_tag_history_items");

            entity.HasIndex(e => e.Hist, "post_tag_history_item_hist");

            entity.HasUuidV7Id(e => e.Id);
            entity.Property(e => e.Hist).HasColumnName("hist");
            entity.HasTag(e => e.Tag);
            entity.Property(e => e.Type).HasColumnName("type");

            entity.HasOne(d => d.HistNavigation).WithMany(p => p.Items)
                .HasForeignKey(d => d.Hist)
                .HasConstraintName("post_tag_history_items_hist_fkey");
        });
    }
}
