using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using CsSsg.Src.Db;
using CsSsg.Src.Post;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Static;

using CsSsg.Test.Fixtures;
using CsSsg.Test.Post;
using StaticObject = CsSsg.Src.SharedTypes.ContentBlob;

namespace CsSsg.Test.Static;

public class RepositoryTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static readonly ILogger Logger = NullLogger.Instance;
    private readonly Func<AppDbContext> _contextFactory = fixture.CreateContext;

    private static async Task<Guid> CreateUserAsync(AppDbContext db, CancellationToken token)
    {
        var userId = Guid.CreateVersion7();
        var email = $"{userId:N}@static-repo.test";
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, email, pass_v2) VALUES ({userId}, {email}, '')",
            token);
        return userId;
    }

    private static StaticObject MakeObject(string slugSuffix = "a")
        => new("text/css", $"s3:static:{slugSuffix}", 1);

    [Theory]
    [InlineData(-1, "text/css", "s3:static:loc", "valid.css", "Conflict")]
    [InlineData(2147483648, "text/css", "s3:static:loc", "valid.css", "TooLong")]
    [InlineData(1, "", "s3:static:loc", "valid.css", "Conflict")]
    [InlineData(1, "long", "s3:static:loc", "valid.css", "TooLong")]
    [InlineData(1, "text/css", "", "valid.css", "Conflict")]
    [InlineData(1, "text/css", "long", "valid.css", "TooLong")]
    [InlineData(1, "text/css", "s3:static:loc", "", "Conflict")]
    [InlineData(1, "text/css", "s3:static:loc", "long", "TooLong")]
    public async Task TestCreateValidation_ReturnsFailure(long size, string contentType, string location,
        string slugVariant, string expectedName)
    {
        var expected = Enum.Parse<Failure>(expectedName);
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = await CreateUserAsync(db, token);
        contentType = contentType == "long" ? new string('a', 256) : contentType;
        location = location == "long" ? new string('a', 256) : location;
        var slug = slugVariant == "long" ? new string('a', 246) : slugVariant;

        var result = await db.UpsertStaticAsync(userId, slug, new StaticObject(contentType, location, size), token);
        result.RequireFailure(Logger, "create-invalid", expected);
    }

    [Fact]
    public async Task TestUpsertDuplicateSlug_OverwritesWithoutSuffix()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = await CreateUserAsync(db, token);

        var first = (await db.UpsertStaticAsync(userId, "index.css", MakeObject("one"), token))
            .RequireSuccess(Logger, "create-first");
        var second = (await db.UpsertStaticAsync(userId, "index.css", MakeObject("two"), token))
            .RequireSuccess(Logger, "create-second");

        Assert.Equal(new StaticUploadResult("index.css", true), first);
        Assert.Equal(new StaticUploadResult("index.css", false), second);
        var metadata = await db.GetMetadataForStaticAsync("index.css", token, expandRevisions: true);
        Assert.NotNull(metadata);
        Assert.Equal(2, metadata.Value.Item1.RevisionCount);
        Assert.Equal("s3:static:two",
            (await db.GetObjectLocationForSlugAsync("index.css", token)).Match(x => x.ContentLocation, _ => ""));
        Assert.Equal("s3:static:one",
            (await db.GetObjectLocationForSlugAsync("index.css", token, revision: 1))
            .Match(x => x.ContentLocation, _ => ""));
    }

    [Fact]
    public async Task TestRename_ConflictsWhenTargetExists()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = await CreateUserAsync(db, token);
        (await db.UpsertStaticAsync(userId, "source.css", MakeObject("one"), token))
            .RequireSuccess(Logger, "create-source");
        (await db.UpsertStaticAsync(userId, "target.css", MakeObject("two"), token))
            .RequireSuccess(Logger, "create-target");

        (await db.RenameStaticSlugAsync(userId, "missing.css", "new.css", token))
            .RequireFailure(Logger, "rename-missing", Failure.NotFound);
        (await db.RenameStaticSlugAsync(userId, "source.css", "target.css", token))
            .RequireFailure(Logger, "rename-conflict", Failure.Conflict);
        var freeRename = (await db.RenameStaticSlugAsync(userId, "source.css", "renamed.css", token))
            .RequireSuccess(Logger, "rename-free");
        Assert.Equal("renamed.css", freeRename);
        Assert.Null(await db.GetMetadataForStaticAsync("source.css", token));
        Assert.NotNull(await db.GetMetadataForStaticAsync("renamed.css", token));
        Assert.NotNull(await db.GetMetadataForStaticAsync("target.css", token));
    }

    [Fact]
    public async Task TestUpsertConflicts_WhenTargetAppearsWhileWaitingForLock()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = await CreateUserAsync(db, token);
        var source = $"source-{Guid.NewGuid():N}.css";
        var target = $"target-{Guid.NewGuid():N}.css";
        (await db.UpsertStaticAsync(userId, source, MakeObject("one"), token))
            .RequireSuccess(Logger, "create-source");

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"static_asset:" + target}, 0))", token);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE static_assets SET slug = {target} WHERE slug = {source}", token);

        await using var upsertDb = _contextFactory();
        var upsertTask = upsertDb.UpsertStaticAsync(userId, target, MakeObject("two"), token);
        await WaitForAdvisoryLockWaiterAsync(token);
        await transaction.CommitAsync(token);

        var result = await upsertTask;
        result.RequireFailure(Logger, "concurrent-upsert", Failure.Conflict);
    }

    [Fact]
    public async Task TestRenameConflicts_WhenUpsertCreatesTargetWhileWaitingForLock()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = await CreateUserAsync(db, token);
        // The source slug sorts before the target slug so the rename blocks on the source lock first and
        // leaves the target lock available for the concurrent upsert.
        var source = $"a-source-{Guid.NewGuid():N}.css";
        var target = $"z-target-{Guid.NewGuid():N}.css";
        (await db.UpsertStaticAsync(userId, source, MakeObject("one"), token))
            .RequireSuccess(Logger, "create-source");

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"static_asset:" + source}, 0))", token);

        await using var renameDb = _contextFactory();
        var renameTask = renameDb.RenameStaticSlugAsync(userId, source, target, token);
        await WaitForAdvisoryLockWaiterAsync(token);

        await using var upsertDb = _contextFactory();
        (await upsertDb.UpsertStaticAsync(userId, target, MakeObject("two"), token))
            .RequireSuccess(Logger, "concurrent-upsert");
        await transaction.CommitAsync(token);

        var result = await renameTask;
        result.RequireFailure(Logger, "concurrent-rename", Failure.Conflict);
    }

    private async Task WaitForAdvisoryLockWaiterAsync(CancellationToken token)
    {
        await using var monitor = _contextFactory();
        var connection = monitor.Database.GetDbConnection();
        await connection.OpenAsync(token);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted";
            var count = Convert.ToInt64(await command.ExecuteScalarAsync(token));
            if (count > 0)
                return;
            await Task.Delay(20, token);
        }

        throw new TimeoutException("timed out waiting for advisory lock waiter");
    }

    [Fact]
    public async Task TestMetadataUpdateAndConcurrency()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = await CreateUserAsync(db, token);
        (await db.UpsertStaticAsync(userId, "asset.css", MakeObject("one"), token))
            .RequireSuccess(Logger, "create-asset");
        var metadata = await db.GetMetadataForStaticAsync("asset.css", token, expandRevisions: true);
        Assert.NotNull(metadata);
        var (entry, cToken) = metadata.Value;
        Assert.Equal(1, entry.RevisionCount);
        Assert.Equal("text/css", entry.ContentType);

        var invalidContents = new StaticObject("", "s3:static:bad", 1);
        (await db.UpdateStaticObjectAsync(userId, "asset.css", invalidContents, cToken, token))
            .RequireFailure(Logger, "update-invalid-content", Failure.Conflict);
        var invalidLocation = new StaticObject("text/css", "", 1);
        (await db.UpdateStaticObjectAsync(userId, "asset.css", invalidLocation, cToken, token))
            .RequireFailure(Logger, "update-invalid-location", Failure.Conflict);

        var updateResult = await db.UpdateStaticObjectAsync(userId, "asset.css", MakeObject("two"), cToken, token);
        updateResult.RequireSuccess(Logger, "update-asset");
        var updated = await db.GetMetadataForStaticAsync("asset.css", token, expandRevisions: true);
        Assert.NotNull(updated);
        Assert.Equal(2, updated.Value.Item1.RevisionCount);
        Assert.NotEqual(cToken, updated.Value.Item2);

        var stale = await db.UpdateStaticObjectAsync(userId, "asset.css", MakeObject("three"), cToken, token);
        stale.RequireFailure(Logger, "update-stale", Failure.Conflict);
        var missing = await db.UpdateStaticObjectAsync(userId, "missing.css", MakeObject("four"),
            updated.Value.Item2, token);
        missing.RequireFailure(Logger, "update-missing", Failure.NotFound);

        var locations = (await db.GetObjectLocationForSlugAsync("asset.css", token))
            .RequireSuccess(Logger, "fetch-location");
        Assert.Equal("s3:static:two", locations.ContentLocation);
        var revisionOne = (await db.GetObjectLocationForSlugAsync("asset.css", token, revision: 1))
            .RequireSuccess(Logger, "fetch-revision-one");
        Assert.Equal("s3:static:one", revisionOne.ContentLocation);
        var missingRevision = await db.GetObjectLocationForSlugAsync("asset.css", token, revision: 3);
        missingRevision.RequireFailure(Logger, "fetch-missing-revision", Failure.NotFound);
        var missingAsset = await db.GetObjectLocationForSlugAsync("missing.css", token);
        missingAsset.RequireFailure(Logger, "fetch-missing-asset", Failure.NotFound);
    }

    [Fact]
    public async Task TestDelete_ChecksConcurrencyAndDeletesLocations()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = await CreateUserAsync(db, token);
        (await db.UpsertStaticAsync(userId, "delete.css", MakeObject("one"), token))
            .RequireSuccess(Logger, "create-delete-target");
        var metadata = await db.GetMetadataForStaticAsync("delete.css", token);
        Assert.NotNull(metadata);
        var cToken = metadata.Value.Item2;

        var missingDelete = await db.DeleteStaticAsync("missing.css", cToken,
            _ => Option<Failure>.None, token);
        missingDelete.RequireFailure(Logger, "delete-missing", Failure.NotFound);
        var conflictDelete = await db.DeleteStaticAsync("delete.css",
            new SharedContent.ConcurrencyToken(cToken.Value + 100), _ => Option<Failure>.None, token);
        conflictDelete.RequireFailure(Logger, "delete-conflict", Failure.Conflict);

        var deleted = (await db.DeleteStaticAsync("delete.css", cToken,
            _ => Option<Failure>.None, token)).RequireSuccess(Logger, "delete-asset");
        Assert.Equal(["s3:static:one"], deleted.ToList());
        Assert.Null(await db.GetMetadataForStaticAsync("delete.css", token));
    }

    [Fact]
    public async Task TestMetadata_MissingLatestRevisionThrows()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = await CreateUserAsync(db, token);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO static_assets (slug, author_id) VALUES ('broken.css', {userId})", token);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.GetMetadataForStaticAsync("broken.css", token));
    }

    [Fact]
    public async Task TestListing_ReturnsStaticEntries()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = await CreateUserAsync(db, token);
        (await db.UpsertStaticAsync(userId, "listed.css", MakeObject("listed"), token))
            .RequireSuccess(Logger, "create-listed-asset");
        var entries = await db.GetAllStaticEntriesAsync(DateTimeOffset.UtcNow.AddYears(1), 100, token);
        var entry = Assert.Single(entries, e => e.Slug == "listed.css");
        Assert.Equal("text/css", entry.ContentType);
        Assert.Equal(1, entry.RevisionCount);
    }
}
