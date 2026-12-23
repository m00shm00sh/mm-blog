using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using CsSsg.Src.Db;
using CsSsg.Src.Search;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Search;

public class PostSearchEmbeddingProcessorTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory = fixture.CreateContext;

    [Fact]
    public async Task TestProcessor_RetriesFailuresReembedsAndDrainsBatches()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = _contextFactory();
        var authorId = Guid.CreateVersion7();
        var email = $"{authorId:N}@test";
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, email) VALUES ({authorId}, {email})", token);
        var firstPost = await CreatePostAsync(db, authorId, "Retry me", "initial body", token);
        await CreatePostAsync(db, authorId, "Second post", "more text", token);
        await CreatePostAsync(db, authorId, "Third post", "even more text", token);

        var generator = new KeywordEmbeddingGenerator { Throw = true };
        var options = Options.Create(new SearchOptions
        {
            Embeddings = new EmbeddingOptions
            {
                Enabled = true,
                Provider = EmbeddingOptions.ProviderHashing,
                BatchSize = 2
            }
        });
        var processor = new PostSearchEmbeddingProcessor(
            db, generator, options, NullLogger<PostSearchEmbeddingProcessor>.Instance);
        Assert.Equal(0, await processor.ProcessPendingAsync(token));
        Assert.All(generator.Kinds, kind => Assert.Equal(EmbeddingInputKind.Document, kind));

        var failed = await db.PostSearchDocuments.AsNoTracking()
            .SingleAsync(d => d.PostId == firstPost, token);
        Assert.Null(failed.EmbeddingModel);
        Assert.NotNull(failed.EmbeddingAttemptedAt);

        generator.Throw = false;
        Assert.Equal(3, await processor.ProcessPendingAsync(token));
        var embedded = await db.PostSearchDocuments.AsNoTracking()
            .ToListAsync(token);
        Assert.All(embedded, d => Assert.Equal(generator.ModelId, d.EmbeddingModel));
        Assert.All(embedded, d => Assert.NotNull(d.EmbeddedAt));

        await AddRevisionAsync(db, authorId, firstPost, "Retry me", "changed body", token);
        var cleared = await db.PostSearchDocuments.AsNoTracking()
            .SingleAsync(d => d.PostId == firstPost, token);
        Assert.Null(cleared.EmbeddingModel);
        Assert.Equal(1, await processor.ProcessPendingAsync(token));
        var reembedded = await db.PostSearchDocuments.AsNoTracking()
            .SingleAsync(d => d.PostId == firstPost, token);
        Assert.Equal(generator.ModelId, reembedded.EmbeddingModel);
    }

    private static async Task<Guid> CreatePostAsync(
        AppDbContext db, Guid authorId, string title, string body, CancellationToken token)
    {
        var postId = Guid.CreateVersion7();
        var slug = $"embed-{postId:N}";
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {slug}, {authorId})", token);
        await AddRevisionAsync(db, authorId, postId, title, body, token);
        return postId;
    }

    private static async Task AddRevisionAsync(
        AppDbContext db, Guid authorId, Guid postId, string title, string body, CancellationToken token)
    {
        var revisionId = Guid.CreateVersion7();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO post_revisions (id, display_title, contents, author_id, post_id)
             VALUES ({revisionId}, {title}, {body}, {authorId}, {postId})
             """, token);
    }

    private sealed class KeywordEmbeddingGenerator : IEmbeddingGenerator
    {
        public string ModelId => "fake-v1";

        public int Dimensions => SearchOptions.EmbeddingDimensions;

        public bool Throw { get; set; }

        public List<EmbeddingInputKind> Kinds { get; } = [];

        public Task<float[]> EmbedAsync(string text, EmbeddingInputKind kind, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Kinds.Add(kind);
            if (Throw)
                throw new InvalidOperationException("embedding failure");
            var vector = new float[Dimensions];
            vector[0] = 1f;
            return Task.FromResult(vector);
        }
    }
}
