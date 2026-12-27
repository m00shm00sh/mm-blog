using Microsoft.EntityFrameworkCore;
using Npgsql;

using CsSsg.Src.Db;
using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Db;

/// <summary>
/// Exercises the static asset schema, revision triggers, slug conflict resolution, and optimistic concurrency
/// fields directly through SQL.
/// </summary>
public class StaticAssetSchemaTests : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory;

    public StaticAssetSchemaTests(PostgresFixture fixture)
    {
        _contextFactory = fixture.CreateContext;
    }

    [Fact]
    public async Task TestDirectStaticRevisionWrites_MaintainCountersLatestAndPVer()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = Guid.CreateVersion7();
        var assetId = Guid.CreateVersion7();
        var firstRevisionId = Guid.CreateVersion7();
        var secondRevisionId = Guid.CreateVersion7();
        await _createUserAsync(db, userId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO static_assets (id, slug, author_id) VALUES ({assetId}, {assetId:N}, {userId})",
            token);

        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO static_revisions
                 (id, content_length, content_type, location, author_id, asset_id)
             VALUES ({firstRevisionId}, 1, 'text/plain', 'static:one', {userId}, {assetId}),
                    ({secondRevisionId}, 2, 'text/plain', 'static:two', {userId}, {assetId})
             """, token);

        var asset = await db.StaticAssets.AsNoTracking()
            .Where(a => a.Id == assetId)
            .Select(a => new { a.NumberOfRevisions, a.LatestContentRevisionId, a.PVer })
            .SingleAsync(token);
        var revisions = await db.StaticRevisions.AsNoTracking()
            .Where(r => r.AssetId == assetId)
            .OrderBy(r => r.RevisionNumber)
            .Select(r => new { r.Id, r.RevisionNumber })
            .ToListAsync(token);
        Assert.Multiple(
            () => Assert.Equal(2, asset.NumberOfRevisions),
            () => Assert.Equal(secondRevisionId, asset.LatestContentRevisionId),
            () => Assert.Equal(3, asset.PVer),
            () => Assert.Equal([1, 2], revisions.Select(r => r.RevisionNumber)),
            () => Assert.Equal([firstRevisionId, secondRevisionId], revisions.Select(r => r.Id)));

        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM static_revisions WHERE id = {secondRevisionId}", token);

        var afterDelete = await db.StaticAssets.AsNoTracking()
            .Where(a => a.Id == assetId)
            .Select(a => new { a.NumberOfRevisions, a.LatestContentRevisionId, a.PVer })
            .SingleAsync(token);
        Assert.Multiple(
            () => Assert.Equal(2, afterDelete.NumberOfRevisions),
            () => Assert.Equal(firstRevisionId, afterDelete.LatestContentRevisionId),
            () => Assert.Equal(4, afterDelete.PVer));
    }

    [Fact]
    public async Task TestStaticRevisionUpdates_AreRejected()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = Guid.CreateVersion7();
        var assetId = Guid.CreateVersion7();
        var revisionId = Guid.CreateVersion7();
        await _createUserAsync(db, userId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO static_assets (id, slug, author_id) VALUES ({assetId}, {assetId:N}, {userId})",
            token);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO static_revisions (id, content_length, content_type, location, asset_id)
             VALUES ({revisionId}, 1, 'text/plain', 'static:immutable', {assetId})
             """, token);

        var exception = await Assert.ThrowsAsync<PostgresException>(
            async () => await db.Database.ExecuteSqlAsync(
                $"UPDATE static_revisions SET content_type = 'changed' WHERE id = {revisionId}", token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
    }

    [Fact]
    public async Task TestStaticAssetSlugConflictsAndRename_BumpPVer()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = Guid.CreateVersion7();
        var firstId = Guid.CreateVersion7();
        var secondId = Guid.CreateVersion7();
        await _createUserAsync(db, userId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO static_assets (id, slug, author_id) VALUES ({firstId}, 'index.css', {userId})",
            token);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO static_assets (id, slug, author_id) VALUES ({secondId}, 'index.css', {userId})",
            token);

        var slugs = await db.StaticAssets.AsNoTracking()
            .Where(a => a.Id == firstId || a.Id == secondId)
            .Select(a => new { a.Id, a.Slug, a.PVer })
            .ToListAsync(token);
        var resolved = slugs.Single(a => a.Id == secondId);
        Assert.Multiple(
            () => Assert.Equal("index.css", slugs.Single(a => a.Id == firstId).Slug),
            () => Assert.Matches(@"^index\.[0-9a-f]{32}\.css$", resolved.Slug),
            () => Assert.Equal(1, resolved.PVer));

        await db.Database.ExecuteSqlAsync(
            $"UPDATE static_assets SET slug = 'renamed.css' WHERE id = {firstId}", token);
        var renamed = await db.StaticAssets.AsNoTracking()
            .Where(a => a.Id == firstId)
            .Select(a => new { a.Slug, a.PVer })
            .SingleAsync(token);
        Assert.Multiple(
            () => Assert.Equal("renamed.css", renamed.Slug),
            () => Assert.Equal(2, renamed.PVer));
    }

    private static Task _createUserAsync(AppDbContext db, Guid userId)
    {
        var email = $"{userId:N}@static-schema.test";
        return db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, email, pass_v2) VALUES ({userId}, {email}, '')",
            TestContext.Current.CancellationToken);
    }
}
