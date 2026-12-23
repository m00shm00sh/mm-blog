using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Search;
using CsSsg.Src.SharedTypes;

using CsSsg.Test.Fixtures;
using CsSsg.Test.SharedTypes;

namespace CsSsg.Test.Search;

public class PostSearchServiceTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory = fixture.CreateContext;

    [Fact]
    public async Task TestLexicalSearch_RespectsVisibilityAndUpdatesOnNewRevision()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = _contextFactory();
        var authorId = await CreateUserAsync(db, $"search-author-{Guid.NewGuid():N}@test", token);
        var otherId = await CreateUserAsync(db, $"search-other-{Guid.NewGuid():N}@test", token);
        var author = CreatePrincipal(authorId, "public");
        var other = CreatePrincipal(otherId, "public");
        var tagReader = CreatePrincipal(otherId, "public", "secret");

        var publicSlug = await CreatePostAsync(db, authorId,
            "Quantum Mechanics", "Entanglement and wave functions", "public", token);
        var privateSlug = await CreatePostAsync(db, authorId,
            "Secret Quantum Draft", "hidden notes", null, token);
        var taggedSlug = await CreatePostAsync(db, authorId,
            "Tagged Quantum", "needs a secret role", "secret", token);

        var options = Options.Create(new SearchOptions());
        var service = CreateService(db, options, new KeywordEmbeddingGenerator());

        var anonymous = await service.SearchAsync(null, "quantum", token: token);
        AssertAnonymousResults(anonymous, publicSlug);

        var otherResults = await SearchAsync(service, other, "quantum", token);
        Assert.Equal([publicSlug], otherResults.Results.Select(r => r.Slug));

        var authorResults = await SearchAsync(service, author, "quantum", token);
        Assert.Equal(
            new[] { publicSlug, privateSlug, taggedSlug }.OrderBy(s => s, StringComparer.Ordinal),
            authorResults.Results.Select(r => r.Slug).OrderBy(s => s, StringComparer.Ordinal));

        var tagReaderResults = await SearchAsync(service, tagReader, "quantum", token);
        Assert.Equal([publicSlug, taggedSlug], tagReaderResults.Results.Select(r => r.Slug));

        var bodyResults = await SearchAsync(service, author, "entanglement", token);
        Assert.Equal([publicSlug], bodyResults.Results.Select(r => r.Slug));

        var oldBody = await SearchAsync(service, author, "wave", token);
        Assert.Equal([publicSlug], oldBody.Results.Select(r => r.Slug));
        await AddRevisionAsync(db, authorId, publicSlug, "Quantum Mechanics", "Updated thermal details", token);
        var oldSearch = await SearchAsync(service, author, "wave", token);
        Assert.Empty(oldSearch.Results);
        var newSearch = await SearchAsync(service, author, "thermal", token);
        Assert.Equal([publicSlug], newSearch.Results.Select(r => r.Slug));
    }

    [Fact]
    public async Task TestSearch_RanksTitleMatchAboveBodyMatchAndReturnsMetadata()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = _contextFactory();
        var email = $"rank-{Guid.NewGuid():N}@test";
        var authorId = await CreateUserAsync(db, email, token);
        var term = $"rank{Guid.NewGuid():N}";
        var bodySlug = await CreatePostAsync(db, authorId,
            "Body match", $"{term} appears in body", "public", token);
        var titleSlug = await CreatePostAsync(db, authorId,
            $"{term} appears in title", "unrelated body", "public", token);
        var service = CreateService(db, Options.Create(new SearchOptions()),
            new KeywordEmbeddingGenerator());

        var response = await SearchAsync(service, null, term, token);
        Assert.Equal([titleSlug, bodySlug], response.Results.Select(r => r.Slug));
        var top = response.Results[0];
        Assert.Multiple(
            () => Assert.Equal($"{term} appears in title", top.Title),
            () => Assert.Equal(email, top.AuthorHandle),
            () => Assert.Equal(2, top.RevisionCount),
            () => Assert.Contains("public", top.Tags),
            () => Assert.True(top.Score > 0));
    }

    [Fact]
    public async Task TestSearch_ReflectsTagChangesAndPostDeletion()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = _contextFactory();
        var authorId = await CreateUserAsync(db, $"visibility-{Guid.NewGuid():N}@test", token);
        var author = CreatePrincipal(authorId);
        var term = $"visibility{Guid.NewGuid():N}";
        var slug = await CreatePostAsync(db, authorId, $"Visibility {term}", "body", null, token);
        var service = CreateService(db, Options.Create(new SearchOptions()),
            new KeywordEmbeddingGenerator());

        Assert.Empty((await SearchAsync(service, null, term, token)).Results);
        var postId = await db.Posts.AsNoTracking()
            .Where(p => p.Slug == slug)
            .Select(p => p.Id)
            .SingleAsync(token);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO post_tags (post_id, tag) VALUES ({postId}, 'public')", token);
        Assert.Equal([slug], (await SearchAsync(service, null, term, token)).Results.Select(r => r.Slug));

        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM post_tags WHERE post_id = {postId} AND tag = 'public'", token);
        Assert.Empty((await SearchAsync(service, null, term, token)).Results);
        Assert.Equal([slug], (await SearchAsync(service, author, term, token)).Results.Select(r => r.Slug));

        await db.Database.ExecuteSqlAsync($"DELETE FROM posts WHERE id = {postId}", token);
        Assert.Empty((await SearchAsync(service, author, term, token)).Results);
    }

    [Fact]
    public async Task TestSearchValidation_ReturnsEmptyForBlankAndFailureForTooLong()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = _contextFactory();
        var service = CreateService(db, Options.Create(new SearchOptions { MaxQueryLength = 8 }),
            new KeywordEmbeddingGenerator());

        var blank = await service.SearchAsync(null, "   ", token: token);
        Assert.True(blank.IsRight);
        blank.IfRight(r => Assert.Empty(r.Results));
        var tooLong = await service.SearchAsync(null, "123456789", token: token);
        Assert.True(tooLong.IsLeft);
        tooLong.IfLeft(f => Assert.Equal(Failure.TooLong, f));
    }

    [Fact]
    public async Task TestHybridSearch_FindsVectorOnlyMatchAndFallsBackToLexical()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = _contextFactory();
        var authorId = await CreateUserAsync(db, $"hybrid-author-{Guid.NewGuid():N}@test", token);
        var otherId = await CreateUserAsync(db, $"hybrid-other-{Guid.NewGuid():N}@test", token);
        var animalSlug = await CreatePostAsync(db, authorId,
            "Companion animals", "Cats purr loudly", null, token);
        var databaseSlug = await CreatePostAsync(db, authorId,
            "Database tuning", "SQL indexes and queries", null, token);
        var otherAnimalSlug = await CreatePostAsync(db, otherId,
            "Public companion animals", "Cats purr publicly", "public", token);
        var author = CreatePrincipal(authorId);
        var publicReader = CreatePrincipal(otherId, "public");

        var generator = new KeywordEmbeddingGenerator();
        await ProcessPostAsync(db, authorId, animalSlug, generator, token);
        await ProcessPostAsync(db, authorId, databaseSlug, generator, token);
        await ProcessPostAsync(db, otherId, otherAnimalSlug, generator, token);

        var options = CreateOptions(embeddingsEnabled: true);
        var service = new PostSearchService(
            db, generator, options, TestMetrics.Create(), NullLogger<PostSearchService>.Instance);
        var vectorHit = await SearchAsync(service, author, "kitten", token);
        Assert.True(vectorHit.VectorUsed);
        Assert.Equal([animalSlug], vectorHit.Results.Select(r => r.Slug));
        Assert.Contains(EmbeddingInputKind.Document, generator.Kinds);
        Assert.Contains(EmbeddingInputKind.Query, generator.Kinds);

        var publicVectorHit = await SearchAsync(service, publicReader, "kitten", token);
        Assert.True(publicVectorHit.VectorUsed);
        Assert.Equal([otherAnimalSlug], publicVectorHit.Results.Select(r => r.Slug));

        var lexicalOnlyService = new PostSearchService(
            db, generator, Options.Create(new SearchOptions()), TestMetrics.Create(),
            NullLogger<PostSearchService>.Instance);
        var lexicalMiss = await SearchAsync(lexicalOnlyService, author, "kitten", token);
        Assert.False(lexicalMiss.VectorUsed);
        Assert.Empty(lexicalMiss.Results);

        generator.Throw = true;
        var fallback = await SearchAsync(service, author, "purr", token);
        Assert.False(fallback.VectorUsed);
        Assert.Equal([animalSlug], fallback.Results.Select(r => r.Slug));
    }

    [Fact]
    public async Task TestKeysetPagination_ReturnsDistinctPagesAndClampsHardLimit()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = _contextFactory();
        var authorId = await CreateUserAsync(db, $"paging-author-{Guid.NewGuid():N}@test", token);
        var author = CreatePrincipal(authorId);
        var created = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            created.Add(await CreatePostAsync(db, authorId,
                $"Pagination item {i}", $"paginationtoken body {i}", null, token));
        }
        var options = Options.Create(new SearchOptions { DefaultLimit = 2, MaxLimit = 3 });
        var service = CreateService(db, options, new KeywordEmbeddingGenerator());

        var first = await SearchAsync(service, author, "paginationtoken", token);
        Assert.Equal(2, first.Results.Count);
        Assert.NotNull(first.Next);
        var second = await SearchAsync(service, author, "paginationtoken", token,
            cursor: first.Next);
        Assert.Equal(2, second.Results.Count);
        Assert.NotNull(second.Next);
        var third = await SearchAsync(service, author, "paginationtoken", token,
            cursor: second.Next);
        Assert.Single(third.Results);
        Assert.Null(third.Next);

        var pagedSlugs = first.Results.Concat(second.Results).Concat(third.Results)
            .Select(r => r.Slug)
            .ToList();
        Assert.Equal(5, pagedSlugs.Distinct().Count());
        Assert.Equal(
            created.OrderBy(s => s, StringComparer.Ordinal),
            pagedSlugs.OrderBy(s => s, StringComparer.Ordinal));

        var hardLimited = await SearchAsync(service, author, "paginationtoken", token, limit: 100);
        Assert.Equal(3, hardLimited.Results.Count);
        Assert.NotNull(hardLimited.Next);

        var invalidCursor = await service.SearchAsync(
            author, "paginationtoken", cursor: "not-a-cursor", token: token);
        Assert.True(invalidCursor.IsLeft);
        invalidCursor.IfLeft(f => Assert.Equal(Failure.BadRequest, f));
        var mismatchedCursor = await service.SearchAsync(
            author, "differenttoken", cursor: first.Next, token: token);
        Assert.True(mismatchedCursor.IsLeft);
        mismatchedCursor.IfLeft(f => Assert.Equal(Failure.BadRequest, f));
    }

    [Fact]
    public void TestSearchLimits_DefaultIsSoftTwentyWithHigherHardLimit()
    {
        var options = new SearchOptions();
        Assert.Equal(20, options.DefaultLimit);
        Assert.True(options.MaxLimit > options.DefaultLimit);
    }

    [Fact]
    public async Task TestHashingEmbeddingGenerator_ProducesDeterministicNormalizedVectors()
    {
        var generator = new HashingEmbeddingGenerator(SearchOptions.EmbeddingDimensions);
        var first = await generator.EmbedAsync("cats purr quietly", EmbeddingInputKind.Document,
            TestContext.Current.CancellationToken);
        var second = await generator.EmbedAsync("cats purr quietly", EmbeddingInputKind.Document,
            TestContext.Current.CancellationToken);
        var different = await generator.EmbedAsync("sql indexes", EmbeddingInputKind.Document,
            TestContext.Current.CancellationToken);
        Assert.Equal(first, second);
        Assert.NotEqual(first, different);
        var norm = MathF.Sqrt(first.Sum(v => v * v));
        Assert.InRange(norm, 0.999f, 1.001f);
        Assert.Equal(SearchOptions.EmbeddingDimensions, first.Length);
    }

    private static IOptions<SearchOptions> CreateOptions(bool embeddingsEnabled)
        => Options.Create(new SearchOptions
        {
            Embeddings = new EmbeddingOptions
            {
                Enabled = embeddingsEnabled,
                Provider = EmbeddingOptions.ProviderHashing,
                BatchSize = 4
            }
        });

    private static PostSearchService CreateService(
        AppDbContext db, IOptions<SearchOptions> options, IEmbeddingGenerator generator)
        => new(db, generator, options, TestMetrics.Create(), NullLogger<PostSearchService>.Instance);

    private static async Task ProcessPostAsync(
        AppDbContext db, Guid authorId, string slug, IEmbeddingGenerator generator, CancellationToken token)
    {
        var postId = await db.Posts.AsNoTracking()
            .Where(p => p.Slug == slug && p.AuthorId == authorId)
            .Select(p => p.Id)
            .SingleAsync(token);
        var document = await db.PostSearchDocuments.AsNoTracking()
            .SingleAsync(d => d.PostId == postId, token);
        var vector = await generator.EmbedAsync(
            document.Title + "\n" + document.Contents, EmbeddingInputKind.Document, token);
        var literal = EmbeddingVectorLiteral.Format(vector);
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE post_search_documents
             SET embedding = CAST({literal} AS vector),
                 embedding_model = {generator.ModelId},
                 embedded_at = now()
             WHERE post_id = {postId}
             """, token);
    }

    private static async Task<PostSearchResponse> SearchAsync(
        PostSearchService service, ClaimsPrincipal? user, string query, CancellationToken token,
        int limit = 0, string? cursor = null)
    {
        var result = await service.SearchAsync(user, query, limit, cursor, token);
        return result.Match(
            response => response,
            failure => throw new InvalidOperationException($"search failed: {failure}"));
    }

    private static void AssertAnonymousResults(
        LanguageExt.Either<Failure, PostSearchResponse> result, string expectedSlug)
    {
        Assert.True(result.IsRight);
        result.IfRight(response =>
        {
            Assert.False(response.VectorUsed);
            Assert.Equal([expectedSlug], response.Results.Select(r => r.Slug));
        });
    }

    private static ClaimsPrincipal CreatePrincipal(Guid userId, params string[] searchTags)
    {
        List<Claim> claims =
        [
            new(AuthenticationExtensions.UID_CLAIM_NAME, userId.ToString()),
            .. searchTags.Select(tag => new Claim("search", tag))
        ];
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static async Task<Guid> CreateUserAsync(AppDbContext db, string email, CancellationToken token)
    {
        var userId = Guid.CreateVersion7();
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, email) VALUES ({userId}, {email})", token);
        return userId;
    }

    private static async Task<string> CreatePostAsync(
        AppDbContext db, Guid authorId, string title, string body, string? tag, CancellationToken token)
    {
        var postId = Guid.CreateVersion7();
        var slug = $"search-{postId:N}";
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {slug}, {authorId})", token);
        await AddRevisionAsync(db, authorId, slug, title, body, token);
        if (tag is not null)
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO post_tags (post_id, tag) VALUES ({postId}, {tag})", token);
        }
        return slug;
    }

    private static async Task AddRevisionAsync(
        AppDbContext db, Guid authorId, string slug, string title, string body, CancellationToken token)
    {
        var postId = await db.Posts.AsNoTracking()
            .Where(p => p.Slug == slug)
            .Select(p => p.Id)
            .SingleAsync(token);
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
            var lower = text.ToLowerInvariant();
            if (lower.Contains("cat", StringComparison.Ordinal)
                || lower.Contains("feline", StringComparison.Ordinal)
                || lower.Contains("kitten", StringComparison.Ordinal))
                vector[0] = 1f;
            else if (lower.Contains("sql", StringComparison.Ordinal)
                || lower.Contains("database", StringComparison.Ordinal))
                vector[1] = 1f;
            else
                vector[2] = 1f;
            return Task.FromResult(vector);
        }
    }
}
