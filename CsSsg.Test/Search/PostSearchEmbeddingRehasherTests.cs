using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using CsSsg.Src.Db;
using CsSsg.Src.Search;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Search;

public class PostSearchEmbeddingRehasherTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory = fixture.CreateContext;

    [Fact]
    public async Task TestRehasher_RebuildsAllStoredEmbeddingsWithCurrentModel()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = _contextFactory();
        var authorId = Guid.CreateVersion7();
        var email = $"{authorId:N}@test";
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, email) VALUES ({authorId}, {email})", token);
        var firstPost = await CreatePostAsync(db, authorId, "First post", "first body", token);
        var secondPost = await CreatePostAsync(db, authorId, "Second post", "second body", token);
        var options = Options.Create(new SearchOptions
        {
            Embeddings = new EmbeddingOptions
            {
                Enabled = true,
                Provider = EmbeddingOptions.ProviderHashing,
                BatchSize = 1
            }
        });

        var oldGenerator = new KeywordEmbeddingGenerator("model-v1");
        var oldProcessor = new PostSearchEmbeddingProcessor(
            db, oldGenerator, options, NullLogger<PostSearchEmbeddingProcessor>.Instance);
        Assert.Equal(2, await oldProcessor.ProcessPendingAsync(token));
        Assert.All(oldGenerator.Kinds, kind => Assert.Equal(EmbeddingInputKind.Document, kind));

        var newGenerator = new KeywordEmbeddingGenerator("model-v2");
        var newProcessor = new PostSearchEmbeddingProcessor(
            db, newGenerator, options, NullLogger<PostSearchEmbeddingProcessor>.Instance);
        var rehasher = new PostSearchEmbeddingRehasher(db, newProcessor, newGenerator, options);
        Assert.Equal(2, await rehasher.RehashAllAsync(token));

        var documents = await db.PostSearchDocuments.AsNoTracking()
            .OrderBy(d => d.PostId)
            .ToListAsync(token);
        Assert.Equal(2, documents.Count);
        Assert.Contains(documents, d => d.PostId == firstPost && d.EmbeddingModel == "model-v2");
        Assert.Contains(documents, d => d.PostId == secondPost && d.EmbeddingModel == "model-v2");
    }

    private static async Task<Guid> CreatePostAsync(
        AppDbContext db, Guid authorId, string title, string body, CancellationToken token)
    {
        var postId = Guid.CreateVersion7();
        var slug = $"rehash-{postId:N}";
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {slug}, {authorId})", token);
        var revisionId = Guid.CreateVersion7();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO post_revisions (id, display_title, contents, author_id, post_id)
             VALUES ({revisionId}, {title}, {body}, {authorId}, {postId})
             """, token);
        return postId;
    }

    private sealed class KeywordEmbeddingGenerator(string modelId) : IEmbeddingGenerator
    {
        public string ModelId => modelId;

        public int Dimensions => SearchOptions.EmbeddingDimensions;

        public List<EmbeddingInputKind> Kinds { get; } = [];

        public Task<float[]> EmbedAsync(string text, EmbeddingInputKind kind, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Kinds.Add(kind);
            var vector = new float[Dimensions];
            vector[0] = 1f;
            return Task.FromResult(vector);
        }
    }
}
