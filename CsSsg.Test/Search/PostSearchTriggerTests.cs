using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.Search;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Search;

public class PostSearchTriggerTests : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory;

    public PostSearchTriggerTests(PostgresFixture fixture)
    {
        _contextFactory = fixture.CreateContext;
    }

    [Fact]
    public async Task TestSearchDocument_SyncsRevisionEmbeddingAndCascade()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = _contextFactory();
        var userId = Guid.CreateVersion7();
        var postId = Guid.CreateVersion7();
        var slug = $"trigger-search-{postId:N}";
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, email) VALUES ({userId}, {$"{userId:N}@test"})", token);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {slug}, {userId})", token);

        await InsertRevisionAsync(db, userId, postId, "First title", "first body", token);
        var initial = await db.PostSearchDocuments.AsNoTracking().SingleAsync(token);
        Assert.Multiple(
            () => Assert.Equal(postId, initial.PostId),
            () => Assert.Equal("First title", initial.Title),
            () => Assert.Equal("first body", initial.Contents),
            () => Assert.Null(initial.EmbeddingModel));

        var vector = new float[SearchOptions.EmbeddingDimensions];
        vector[0] = 1f;
        var literal = EmbeddingVectorLiteral.Format(vector);
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE post_search_documents
             SET embedding = CAST({literal} AS vector),
                 embedding_model = 'test-model',
                 embedded_at = now()
             WHERE post_id = {postId}
             """, token);

        await InsertRevisionAsync(db, userId, postId, "First title", "first body", token);
        var preserved = await db.PostSearchDocuments.AsNoTracking().SingleAsync(token);
        Assert.Equal("test-model", preserved.EmbeddingModel);

        await InsertRevisionAsync(db, userId, postId, "Second title", "second body", token);
        var changed = await db.PostSearchDocuments.AsNoTracking().SingleAsync(token);
        Assert.Multiple(
            () => Assert.Equal("Second title", changed.Title),
            () => Assert.Equal("second body", changed.Contents),
            () => Assert.Null(changed.EmbeddingModel),
            () => Assert.Null(changed.EmbeddedAt));

        var latestRevisionId = await db.Posts.AsNoTracking()
            .Where(p => p.Id == postId)
            .Select(p => p.LatestContentRevisionId)
            .SingleAsync(token);
        Assert.Equal(latestRevisionId, changed.RevisionId);

        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM post_revisions WHERE id = {changed.RevisionId}", token);
        var afterDelete = await db.PostSearchDocuments.AsNoTracking().SingleAsync(token);
        Assert.Multiple(
            () => Assert.Equal("First title", afterDelete.Title),
            () => Assert.Equal("first body", afterDelete.Contents),
            () => Assert.Null(afterDelete.EmbeddingModel));

        await db.Database.ExecuteSqlAsync($"DELETE FROM posts WHERE id = {postId}", token);
        Assert.Empty(await db.PostSearchDocuments.AsNoTracking().ToListAsync(token));
    }

    private static async Task InsertRevisionAsync(
        AppDbContext db, Guid userId, Guid postId, string title, string body, CancellationToken token)
    {
        var revisionId = Guid.CreateVersion7();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO post_revisions (id, display_title, contents, author_id, post_id)
             VALUES ({revisionId}, {title}, {body}, {userId}, {postId})
             """, token);
    }
}
