using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Search;

namespace CsSsg.Src.Db;

public partial class AppDbContext
{
    private static void ConfigureSearchModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("vector");

        modelBuilder.Entity<PostSearchDocument>(entity =>
        {
            entity.HasKey(e => e.PostId).HasName("post_search_documents_pkey");

            entity.ToTable("post_search_documents");

            entity.Property(e => e.PostId).HasColumnName("post_id");
            entity.Property(e => e.RevisionId).HasColumnName("revision_id");
            entity.Property(e => e.Title)
                .HasMaxLength(250)
                .HasColumnName("title");
            entity.Property(e => e.Contents).HasColumnName("contents");
            entity.Property(e => e.SearchTsv)
                .HasColumnType("tsvector")
                .HasColumnName("search_tsv")
                .ValueGeneratedOnAdd();
            entity.Property(e => e.Embedding)
                .HasColumnType($"vector({SearchOptions.EmbeddingDimensions})")
                .HasColumnName("embedding");
            entity.Property(e => e.EmbeddingModel)
                .HasMaxLength(128)
                .HasColumnName("embedding_model");
            entity.Property(e => e.EmbeddedAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("embedded_at");
            entity.Property(e => e.EmbeddingAttemptedAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("embedding_attempted_at");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");

            entity.HasOne<Post>().WithOne()
                .HasForeignKey<PostSearchDocument>(d => d.PostId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("post_search_documents_post_id_fkey");
            entity.HasOne<PostRevision>().WithOne()
                .HasForeignKey<PostSearchDocument>(d => d.RevisionId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("post_search_documents_revision_id_fkey");
        });
    }
}
