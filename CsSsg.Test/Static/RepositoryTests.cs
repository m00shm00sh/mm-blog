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

        var result = await db.CreateNewStaticAsync(userId, slug, new StaticObject(contentType, location, size), token);
        result.RequireFailure(Logger, "create-invalid", expected);
    }

    [Fact]
    public async Task TestCreateDuplicateSlug_ResolvesAndReadsBack()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = await CreateUserAsync(db, token);

        var first = (await db.CreateNewStaticAsync(userId, "index.css", MakeObject("one"), token))
            .RequireSuccess(Logger, "create-first");
        var second = (await db.CreateNewStaticAsync(userId, "index.css", MakeObject("two"), token))
            .RequireSuccess(Logger, "create-second");

        Assert.Equal("index.css", first.InsertedName);
        Assert.False(first.DidDuplicateResolution);
        Assert.Matches(@"^index\.[0-9a-f]{32}\.css$", second.InsertedName);
        Assert.True(second.DidDuplicateResolution);
    }

    [Fact]
    public async Task TestMetadataUpdateAndConcurrency()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var userId = await CreateUserAsync(db, token);
        (await db.CreateNewStaticAsync(userId, "asset.css", MakeObject("one"), token))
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
        (await db.CreateNewStaticAsync(userId, "delete.css", MakeObject("one"), token))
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
        (await db.CreateNewStaticAsync(userId, "listed.css", MakeObject("listed"), token))
            .RequireSuccess(Logger, "create-listed-asset");
        var entries = await db.GetAllStaticEntriesAsync(DateTimeOffset.UtcNow.AddYears(1), 100, token);
        var entry = Assert.Single(entries, e => e.Slug == "listed.css");
        Assert.Equal("text/css", entry.ContentType);
        Assert.Equal(1, entry.RevisionCount);
    }
}
