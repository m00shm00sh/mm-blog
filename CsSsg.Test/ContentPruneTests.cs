using LanguageExt;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.Post;
using CsSsg.Src.Static;
using CsSsg.Src.SharedTypes;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test;

public class ContentPruneTests : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory;

    public ContentPruneTests(PostgresFixture fixture)
    {
        _contextFactory = fixture.CreateContext;
    }

    [Fact]
    public async Task TestPrunePost_RemovesHistoryAndPreservesLatestAndSequence()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = Guid.CreateVersion7();
        var postId = Guid.CreateVersion7();
        var slug = $"prune-post-{Guid.NewGuid():N}";
        await _createUserAsync(db, userId, token);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {slug}, {userId})", token);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO post_revisions (display_title, contents, author_id, post_id)
             VALUES ('first', 'one', {userId}, {postId}),
                    ('latest', 'two', {userId}, {postId})
             """, token);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO post_tags (post_id, tag) VALUES ({postId}, 'public')", token);
        var before = await db.Posts.AsNoTracking()
            .Where(p => p.Id == postId)
            .Select(p => new { p.LatestContentRevisionId, p.PVer })
            .SingleAsync(token);
        var latestBefore = before.LatestContentRevisionId;

        var result = await db.PrunePostRevisionsAsync(slug, new SharedContent.ConcurrencyToken(before.PVer), token);
        Assert.True(result.IsNone, $"prune failed: {result}");

        var post = await db.Posts.AsNoTracking()
            .Where(p => p.Id == postId)
            .Select(p => new { p.NumberOfRevisions, p.LatestContentRevisionId })
            .SingleAsync(token);
        var revisions = await db.PostRevisions.AsNoTracking()
            .Where(r => r.PostId == postId)
            .Select(r => new { r.Id, r.RevisionNumber, r.DisplayTitle })
            .ToListAsync(token);
        var revision = Assert.Single(revisions);
        Assert.Multiple(
            () => Assert.Equal(latestBefore, post.LatestContentRevisionId),
            () => Assert.Equal(3, post.NumberOfRevisions),
            () => Assert.Equal((latestBefore, 2, "latest"), (revision.Id, revision.RevisionNumber,
                revision.DisplayTitle)),
            () => Assert.Equal(0, db.PostTagHistories.Count(h => h.PostId == postId)),
            () => Assert.Equal(1, db.PostTags.Count(t => t.PostId == postId && t.Tag == "public")));

        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO post_revisions (display_title, contents, author_id, post_id) VALUES ('next', 'three', {userId}, {postId})",
            token);
        var nextRevision = await db.PostRevisions.AsNoTracking()
            .Where(r => r.PostId == postId)
            .OrderByDescending(r => r.RevisionNumber)
            .Select(r => new { r.RevisionNumber, r.DisplayTitle })
            .FirstAsync(token);
        var nextPost = await db.Posts.AsNoTracking()
            .Where(p => p.Id == postId)
            .Select(p => new { p.NumberOfRevisions, p.LatestContentRevisionId })
            .SingleAsync(token);
        Assert.Equal((4, "next"), (nextRevision.RevisionNumber, nextRevision.DisplayTitle));
        Assert.Equal(4, nextPost.NumberOfRevisions);
        Assert.NotEqual(latestBefore, nextPost.LatestContentRevisionId);

        Assert.True((await db.PrunePostRevisionsAsync(slug, new SharedContent.ConcurrencyToken(before.PVer), token))
            .IsNone);
        var conflict = await db.PrunePostRevisionsAsync(slug, new SharedContent.ConcurrencyToken(9), token);
        Assert.Equal(Failure.Conflict, conflict.Match(failure => failure, () => default(Failure)));
        var missing = await db.PrunePostRevisionsAsync($"missing-{Guid.NewGuid():N}",
            new SharedContent.ConcurrencyToken(), token);
        Assert.Equal(Failure.NotFound, missing.Match(failure => failure, () => default(Failure)));
    }

    [Fact]
    public async Task TestPruneMedia_RemovesHistoryAndMarksDeletedBlobs()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = Guid.CreateVersion7();
        var mediaId = Guid.CreateVersion7();
        var slug = $"prune-media-{Guid.NewGuid():N}";
        var oldLocation = "seed:old-" + Guid.NewGuid().ToString("N");
        var latestLocation = "seed:latest-" + Guid.NewGuid().ToString("N");
        await _createUserAsync(db, userId, token);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO media (id, slug, author_id) VALUES ({mediaId}, {slug}, {userId})", token);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO media_revisions (content_length, content_type, location, author_id, media_id)
             VALUES (1, 'text/plain', {oldLocation}, {userId}, {mediaId}),
                    (2, 'text/plain', {latestLocation}, {userId}, {mediaId})
             """, token);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO media_tags (media_id, tag) VALUES ({mediaId}, 'unlisted')", token);
        var before = await db.Media.AsNoTracking()
            .Where(m => m.Id == mediaId)
            .Select(m => new { m.LatestContentRevisionId, m.PVer })
            .SingleAsync(token);
        var latestBefore = before.LatestContentRevisionId;

        var result = await db.PruneMediaRevisionsAsync(slug, new SharedContent.ConcurrencyToken(before.PVer), token);
        Assert.True(result.IsNone, $"prune failed: {result}");

        var media = await db.Media.AsNoTracking()
            .Where(m => m.Id == mediaId)
            .Select(m => new { m.NumberOfRevisions, m.LatestContentRevisionId })
            .SingleAsync(token);
        var revisions = await db.MediaRevisions.AsNoTracking()
            .Where(r => r.MediaId == mediaId)
            .Select(r => new { r.Id, r.RevisionNumber, r.Location })
            .ToListAsync(token);
        var revision = Assert.Single(revisions);
        Assert.Multiple(
            () => Assert.Equal(latestBefore, media.LatestContentRevisionId),
            () => Assert.Equal(3, media.NumberOfRevisions),
            () => Assert.Equal((latestBefore, 2, latestLocation), (revision.Id, revision.RevisionNumber,
                revision.Location)),
            () => Assert.Equal(0, db.MediaTagHistories.Count(h => h.MediaId == mediaId)),
            () => Assert.Equal(1, db.MediaTags.Count(t => t.MediaId == mediaId && t.Tag == "unlisted")));

        var journal = await db.InflightBlobs.AsNoTracking()
            .Where(b => b.Location == oldLocation || b.Location == latestLocation)
            .Select(b => new { b.Location, b.State })
            .ToListAsync(token);
        var entry = Assert.Single(journal);
        Assert.Equal((oldLocation, InflightBlobState.PendingDelete), (entry.Location, entry.State));

        var conflict = await db.PruneMediaRevisionsAsync(slug, new SharedContent.ConcurrencyToken(99), token);
        Assert.True(conflict.IsSome);
        Assert.Equal(Failure.Conflict, conflict.Match(f => f, () => default(Failure)));
        var missing = await db.PruneMediaRevisionsAsync($"missing-{Guid.NewGuid():N}",
            new SharedContent.ConcurrencyToken(1), token);
        Assert.True(missing.IsSome);
        Assert.Equal(Failure.NotFound, missing.Match(f => f, () => default(Failure)));
    }

    [Fact]
    public async Task TestPruneStatic_RemovesHistoryAndMarksDeletedBlobs()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = Guid.CreateVersion7();
        var assetId = Guid.CreateVersion7();
        var slug = $"prune-static-{Guid.NewGuid():N}";
        var oldLocation = "seed:static-old-" + Guid.NewGuid().ToString("N");
        var latestLocation = "seed:static-latest-" + Guid.NewGuid().ToString("N");
        await _createUserAsync(db, userId, token);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO static_assets (id, slug, author_id) VALUES ({assetId}, {slug}, {userId})", token);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO static_revisions (content_length, content_type, location, author_id, asset_id)
             VALUES (3, 'text/css', {oldLocation}, {userId}, {assetId}),
                    (4, 'text/css', {latestLocation}, {userId}, {assetId})
             """, token);
        var before = await db.StaticAssets.AsNoTracking()
            .Where(a => a.Id == assetId)
            .Select(a => new { a.LatestContentRevisionId, a.PVer })
            .SingleAsync(token);
        var latestBefore = before.LatestContentRevisionId;

        var result = await db.PruneStaticRevisionsAsync(slug, new SharedContent.ConcurrencyToken(before.PVer), token);
        Assert.True(result.IsNone, $"prune failed: {result}");

        var asset = await db.StaticAssets.AsNoTracking()
            .Where(a => a.Id == assetId)
            .Select(a => new { a.NumberOfRevisions, a.LatestContentRevisionId })
            .SingleAsync(token);
        var revisions = await db.StaticRevisions.AsNoTracking()
            .Where(r => r.AssetId == assetId)
            .Select(r => new { r.Id, r.RevisionNumber, r.Location })
            .ToListAsync(token);
        var revision = Assert.Single(revisions);
        Assert.Multiple(
            () => Assert.Equal(latestBefore, asset.LatestContentRevisionId),
            () => Assert.Equal(2, asset.NumberOfRevisions),
            () => Assert.Equal((latestBefore, 2, latestLocation), (revision.Id, revision.RevisionNumber,
                revision.Location)));

        var journal = await db.InflightBlobs.AsNoTracking()
            .Where(b => b.Location == oldLocation || b.Location == latestLocation)
            .Select(b => new { b.Location, b.State })
            .ToListAsync(token);
        var entry = Assert.Single(journal);
        Assert.Equal((oldLocation, InflightBlobState.PendingDelete), (entry.Location, entry.State));

        var conflict = await db.PruneStaticRevisionsAsync(slug, new SharedContent.ConcurrencyToken(99), token);
        Assert.True(conflict.IsSome);
        Assert.Equal(Failure.Conflict, conflict.Match(f => f, () => default(Failure)));
        var missing = await db.PruneStaticRevisionsAsync($"missing-{Guid.NewGuid():N}",
            new SharedContent.ConcurrencyToken(1), token);
        Assert.True(missing.IsSome);
        Assert.Equal(Failure.NotFound, missing.Match(f => f, () => default(Failure)));
    }

    [Fact]
    public async Task TestPrunePost_ThrowsWhenLatestRevisionIsMissing()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = Guid.CreateVersion7();
        var postId = Guid.CreateVersion7();
        var slug = $"broken-post-{Guid.NewGuid():N}";
        await _createUserAsync(db, userId, token);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {slug}, {userId})", token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            db.PrunePostRevisionsAsync(slug, new SharedContent.ConcurrencyToken(1), token));
    }

    private static Task<int> _createUserAsync(AppDbContext db, Guid id, CancellationToken token)
    {
        var email = id.ToString("N") + "@prune.test";
        return db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, email, pass_v2) VALUES ({id}, {email}, '')", token);
    }
}
