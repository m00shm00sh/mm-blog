using Microsoft.EntityFrameworkCore;

namespace CsSsg.Src.Db;

public partial class AppDbContext : DbContext
{
    public AppDbContext() { }

    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public virtual DbSet<Medium> Media { get; set; }

    public virtual DbSet<StaticAsset> StaticAssets { get; set; }

    public virtual DbSet<StaticRevision> StaticRevisions { get; set; }

    public virtual DbSet<MediaBlob> MediaBlobs { get; set; }

    public virtual DbSet<InflightBlob> InflightBlobs { get; set; }

    public virtual DbSet<S3Label> S3Labels { get; set; }

    public virtual DbSet<MediaTag> MediaTags { get; set; }

    public virtual DbSet<MediaRevision> MediaRevisions { get; set; }

    public virtual DbSet<MediaTagHistory> MediaTagHistories { get; set; }

    public virtual DbSet<MediaTagHistoryItem> MediaTagHistoryItems { get; set; }

    public virtual DbSet<Post> Posts { get; set; }

    public virtual DbSet<PostRevision> PostRevisions { get; set; }

    public virtual DbSet<PostTag> PostTags { get; set; }

    public virtual DbSet<PostTagHistory> PostTagHistories { get; set; }

    public virtual DbSet<PostTagHistoryItem> PostTagHistoryItems { get; set; }

    public virtual DbSet<PostComment> PostComments { get; set; }

    public virtual DbSet<PostCommentRevision> PostCommentRevisions { get; set; }

    public virtual DbSet<User> Users { get; set; }

    public virtual DbSet<UserRole> UserRoles { get; set; }

    public virtual DbSet<UserRoleHistory> UserRoleHistories { get; set; }

    public virtual DbSet<ApiKey> ApiKeys { get; set; }

    public virtual DbSet<ApiKeyPermit> ApiKeyPermits { get; set; }

    public virtual DbSet<ApiKeyPermitRevocation> ApiKeyPermitRevocations { get; set; }

    public virtual DbSet<PostSearchDocument> PostSearchDocuments { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder
            .HasPostgresEnum("role_namespace", ["search", "view", "edit", "special", "edit_comment"])
            .HasPostgresEnum("tag_history_item_type", ["add", "del"])
            .HasPostgresEnum("inflight_blob_state", ["pending_write", "pending_delete"])
            .HasPostgresEnum("api_key_permit_mode", ["inherit", "limit"]);

        ConfigureMediaModel(modelBuilder);
        ConfigureStaticAssetModel(modelBuilder);
        ConfigureMediaBlobModel(modelBuilder);
        ConfigureInflightBlobModel(modelBuilder);
        ConfigureS3LabelModel(modelBuilder);
        ConfigurePostModel(modelBuilder);
        ConfigureCommentModel(modelBuilder);
        ConfigureUserModel(modelBuilder);
        ConfigureApiKeyModel(modelBuilder);
        ConfigureSearchModel(modelBuilder);
    }
}
