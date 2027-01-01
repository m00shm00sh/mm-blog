using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.User;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test.User;

public class UsageTests : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory;

    public UsageTests(PostgresFixture fixture)
    {
        _contextFactory = fixture.CreateContext;
    }

    [Fact]
    public async Task TestGetUsageForUsers_SumsAllRevisionsAndKeepsUsersSeparate()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var ownerId = Guid.CreateVersion7();
        var otherId = Guid.CreateVersion7();
        var emptyId = Guid.CreateVersion7();
        var ownerPostId = Guid.CreateVersion7();
        var otherPostId = Guid.CreateVersion7();
        var ownerMediaId = Guid.CreateVersion7();
        await _createUserAsync(db, ownerId, "usage-owner@test.invalid", token);
        await _createUserAsync(db, otherId, "usage-other@test.invalid", token);
        await _createUserAsync(db, emptyId, "usage-empty@test.invalid", token);

        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({ownerPostId}, {ownerPostId:N}, {ownerId})", token);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO post_revisions (display_title, contents, author_id, post_id)
             VALUES ('title', 'abc', {ownerId}, {ownerPostId}),
                    ('title', {"e\u0301"}, {ownerId}, {ownerPostId})
             """, token);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO media (id, slug, author_id) VALUES ({ownerMediaId}, {ownerMediaId:N}, {ownerId})", token);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO media_revisions (content_length, content_type, location, author_id, media_id)
             VALUES (10, 'text/plain', 'one', {ownerId}, {ownerMediaId}),
                    (20, 'text/plain', 'two', {ownerId}, {ownerMediaId})
             """, token);

        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({otherPostId}, {otherPostId:N}, {otherId})", token);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO post_revisions (display_title, contents, author_id, post_id)
             VALUES ('other', 'zz', {otherId}, {otherPostId})
             """, token);

        var usage = await db.GetUsageForUsersAsync([ownerId, otherId, emptyId], token);

        var owner = usage[ownerId];
        Assert.Multiple(
            () => Assert.Equal(1, owner.ArticleCount),
            () => Assert.Equal(5, owner.ArticleCharacterCount),
            () => Assert.Equal(6, owner.ArticleStorageBytes),
            () => Assert.Equal(1, owner.MediaCount),
            () => Assert.Equal(30, owner.MediaStorageBytes));
        var other = usage[otherId];
        Assert.Multiple(
            () => Assert.Equal(1, other.ArticleCount),
            () => Assert.Equal(2, other.ArticleCharacterCount),
            () => Assert.Equal(2, other.ArticleStorageBytes),
            () => Assert.Equal(0, other.MediaCount),
            () => Assert.Equal(0, other.MediaStorageBytes));
        var empty = usage[emptyId];
        Assert.Equal(default, empty);
    }

    [Fact]
    public async Task TestGetUsageForUsers_EmptyRequestReturnsEmptyMap()
    {
        await using var db = _contextFactory();
        var usage = await db.GetUsageForUsersAsync([], TestContext.Current.CancellationToken);
        Assert.Empty(usage);
    }

    private static Task<int> _createUserAsync(AppDbContext db, Guid id, string email, CancellationToken token)
        => db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, email, pass_v2) VALUES ({id}, {email}, '')", token);
}
