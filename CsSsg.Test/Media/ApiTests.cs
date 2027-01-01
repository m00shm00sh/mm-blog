using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.Media;
using CsSsg.Src.Storage;
using CsSsg.Src.Post;
using Revision = CsSsg.Src.SharedTypes.ContentRevision;
using Routing = CsSsg.Src.Media.Routing;
using static CsSsg.Src.Media.RoutingImpl;
using static CsSsg.Src.Post.IManageCommand;
using IRevision = CsSsg.Src.Post.IRevisionWithAuthor;
using RepositoryConstants = CsSsg.Src.Post.RepositoryConstants;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;
using static CsSsg.Src.User.RoutingExtensions;

using CsSsg.Test.Fixtures;
using CsSsg.Test.Post;
using CsSsg.Test.SharedTypes;
using PostApi = CsSsg.Test.Post.ApiTests;
using CsSsg.Test.StreamSupport;
using CsSsg.Test.User;

namespace CsSsg.Test.Media;

public partial class ApiTests : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>,
    IClassFixture<GarageFixture>
{
    #region Create media tests

    [Fact]
    public async Task TestCreateMedia()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("a/a", stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");


        var mediaId = await dbContext.Media
            .Where(m => m.Slug == slug)
            .Select(m => m.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
        var revIds = await dbContext.MediaRevisions
            .Where(r => r.MediaId == mediaId)
            .Select(r => r.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Single(revIds);
    }

    [Fact]
    public async Task TestCreateMedia_EnforcesSizeLimit()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        var len = await dbContext.GetUserMediaUploadSizeLimitAsync(user, TestContext.Current.CancellationToken);
        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, len + 1);
        var file = _makeMediaObject("a/a", stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "insert-media", Failure.TooLong);
    }

    [Fact]
    public async Task TestCreateMedia_ResolvesInsertDuplicates()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("a/a", stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug1 = result.RequireSuccess(_logger, "create-media");
        stream.Seekable = true;
        stream.Seek(0, SeekOrigin.Begin);
        result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug2 = result.RequireSuccess(_logger, "create-media");

        var slugs = new[] { slug1, slug2 } as IEnumerable<string>;
        var mediaIds = await dbContext.Media
            .Where(p => slugs.Contains(p.Slug))
            .Select(p => p.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, mediaIds.Count);
        var revIds = await dbContext.MediaRevisions
            .Where(r => mediaIds.Contains(r.MediaId))
            .Select(r => r.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, revIds.Count);
    }

    [Fact]
    public async Task TestCreateMedia_ResolvesInsertDuplicates_WithoutExtension_OmitsTrailingDot()
    {
        await using var dbContext = _contextFactory();
        var (_, user) = await _nextUserAsync(dbContext);
        var token = TestContext.Current.CancellationToken;
        const string cType = "xxx/aaa";

        _logger.LogInformation("Create two extensionless media entries");
        var firstName = $"smiley{_nextFileId}";
        await using var firstStream = new RepeatingByteStream(1, 1);
        var firstResult = await MediaRouting.DoSubmitMediaCreationAsync(firstName,
            _makeMediaObject(cType, firstStream), firstStream, user,
            new StorageConnections(dbContext), token);
        var firstSlug = firstResult.RequireSuccess(_logger, "create-media-1");

        var secondName = $"smiley{_nextFileId}";
        await using var secondStream = new RepeatingByteStream(1, 1);
        var secondResult = await MediaRouting.DoSubmitMediaCreationAsync(secondName,
            _makeMediaObject(cType, secondStream), secondStream, user,
            new StorageConnections(dbContext), token);
        var secondSlug = secondResult.RequireSuccess(_logger, "create-media-2");

        _logger.LogInformation("Rename the first entry to the second entry's slug");
        var renameResult = await MediaRouting.DoSubmitRenameForNameAsync(firstSlug, user.RequireUid(),
            new Rename(secondSlug), new SharedContent.ConcurrencyToken(), dbContext, token);
        var resolvedSlug = renameResult.RequireSuccess(_logger, "rename-media");

        Assert.False(resolvedSlug.EndsWith('.'));
        Assert.Equal(1, resolvedSlug.Count(c => c == '.'));
        var suffix = resolvedSlug[(resolvedSlug.LastIndexOf('.') + 1)..];
        Assert.Matches("^[0-9a-f]{32}$", suffix);
        Assert.Equal('7', suffix[12]);
    }

    [InlineData(-1)]
    [InlineData(2)]
    [Theory]
    public async Task TestCreateMedia_ThenFetchInvalidRevision_Fails(int revNum)
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-media");
        stream.Seekable = true;
        stream.Seek(0, SeekOrigin.Begin);
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Attempt to fetch revision");
        (await MediaRouting.DoGetMediaForNameAsync(inserted, cToken, new StorageConnections(dbContext),
            TestContext.Current.CancellationToken, revNum))
            .RequireFailure(_logger, "fetch-media", Failure.NotFound);
    }
    [Fact]
    public async Task TestCreateMedia_ThenFetchIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-media");
        stream.Seekable = true;
        stream.Seek(0, SeekOrigin.Begin);
        var fileData = await stream.SaveToArrayAsync(TestContext.Current.CancellationToken);
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Fetch entry");
        var fetchResult =
            (await MediaRouting.DoGetMediaForNameAsync(inserted, cToken, new StorageConnections(dbContext),
                TestContext.Current.CancellationToken))
                .RequireSuccess(_logger, "fetch-media");
        await using var gotStream = fetchResult.Item2;
        var gotData = await gotStream.SaveToArrayAsync(TestContext.Current.CancellationToken);
        var gotCType = fetchResult.Item1.ContentType;
        Assert.Equal(fileData, gotData);
        Assert.Equal(cType, gotCType);
    }

    [Fact]
    public async Task TestCreateMedia_ThenFetchListing()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-media");

        _logger.LogInformation("Fetch listing");
        var utcNow = DateTime.UtcNow;
        var entries = (await MediaRouting.DoGetAllAvailableMediaEntriesForUserAsync(user, 2, utcNow,
                dbContext, TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "media-listing")
            .ToList();
        var entry = entries.Single(e => e.Slug == inserted);
        Assert.Equal(cType, entry.ContentType);
        Assert.Equal(inserted, entry.Slug);
        Assert.DoesNotContain(RepositoryConstants.TAG_PUBLIC, entry.Tags);
    }

    [Fact]
    public async Task TestAdminContent_CanListAnotherUsersMedia()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (ownerEmail, owner) = await _nextUserAsync(dbContext);
        var (_, adminClaims) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media as owner");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("xxx/aaa", stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, owner,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-media");

        var admin = await dbContext.GrantRolesAndRefreshClaimsAsync(adminClaims,
            TestContext.Current.CancellationToken,
            (RoleNamespace.Special, CsSsg.Src.User.RepositoryConstants.TAG_ADMIN_CONTENT));

        var entries = (await MediaRouting.DoGetAllAvailableMediaEntriesForUserAsync(admin, 10, DateTime.UtcNow,
                dbContext, TestContext.Current.CancellationToken, userEmail: ownerEmail))
            .RequireSuccess(_logger, "admin-media-listing")
            .ToList();
        var entry = Assert.Single(entries, e => e.Slug == inserted);
        Assert.Equal(AccessLevel.FullControl, entry.AccessLevel);
    }

    [Fact]
    public async Task TestNonAdmin_CannotListAnotherUsersMedia()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (ownerEmail, owner) = await _nextUserAsync(dbContext);
        var (_, otherClaims) = await _nextUserAsync(dbContext);

        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("xxx/aaa", stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, owner,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        result.RequireSuccess(_logger, "create-media");

        var entries = await MediaRouting.DoGetAllAvailableMediaEntriesForUserAsync(otherClaims, 10, DateTime.UtcNow,
            dbContext, TestContext.Current.CancellationToken, userEmail: ownerEmail);
        entries.RequireFailure(_logger, "non-admin-media-listing", Failure.NotPermitted);
    }

    public static IList<object[]> InvalidFileSlugs =
    [
        ["--", Failure.Conflict], // resolves to ""
        ["-", Failure.Conflict], // resolves to ""
        ["", Failure.Conflict],
        [new string('a', 255), Failure.TooLong] // the current TITLE_MAXLEN is 250
    ];

    [Theory]
    [MemberData(nameof(InvalidFileSlugs))]
    public async Task TestCreateMedia_FailsForInvalidFileSlug(string fileSlug, object /* Failure */ expFailCode)
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/yyy";
        var file = _makeMediaObject(cType, stream);
        var result = await MediaRouting.DoSubmitMediaCreationAsync(fileSlug, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "insert-media", (Failure)expFailCode);
    }

    public static IList<object[]> InvalidContentTypes =
    [
        ["", Failure.Conflict],
        [new string('a', 256), Failure.TooLong] // the current CTYPE_MAXLEN is 255
    ];

    [Theory]
    [MemberData(nameof(InvalidContentTypes))]
    public async Task TestCreateMedia_FailsForEmptyContentType(string cType, object /* Failure*/ expFailCode)
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject(cType, stream);
        var result = await MediaRouting.DoSubmitMediaCreationAsync(cType, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "insert-media", (Failure)expFailCode);
    }

    [Fact]
    public async Task TestCreateMedia_FailsForInvalidUser()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        var nullUser = AuthenticationExtensions.NullUser;

        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("a/a", stream);
        var result = await MediaRouting.DoSubmitMediaCreationAsync("a", file, stream, nullUser,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "insert-media", Failure.NotPermitted);
    }

    [Fact]
    public async Task TestCreateMedia_ThenFetchRenderedEntry_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions to increment permissions version on db side");
        (await MediaRouting.DoSubmitChangeTagsForNameAsync(inserted, uid, new SetTags(new PostTags(PostVisibility.Unlisted)), cToken,
                dbContext, TestContext.Current.CancellationToken))
            .IfSome(f => Assert.Fail($"chperm: {f}"));

        _logger.LogInformation("Attempt to fetch entry");
        (await MediaRouting.DoGetMediaForNameAsync(inserted, cToken, new StorageConnections(dbContext),
            TestContext.Current.CancellationToken))
            .RequireFailure(_logger, "fetch-media", Failure.Conflict);
    }

    #endregion

    #region Fetch media tests

    [Fact]
    public async Task TestFetchEntry_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var cToken = new SharedContent.ConcurrencyToken();
        var entry = await MediaRouting.DoGetMediaForNameAsync(IMPOSSIBLE_SLUG, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        entry.IfRight(_ => Assert.Fail("got content but shouldn't've"));
    }

    #endregion

    #region Update media tests

    [Fact]
    public async Task TestCreateMedia_ThenUpdateIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Update media");
        await using var stream2 = new RepeatingByteStream(2, 2);
        var cType2 = "xxx/bbb";
        var newFile = _makeMediaObject(cType2, stream2);
        var updateResult = await MediaRouting.DoSubmitMediaEditForNameAsync(slug, user, newFile, stream2, false, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        updateResult.IfSome(failCode => Assert.Fail($"update failed: {failCode}"));
    }

    [Fact]
    public async Task TestCreateMedia_ThenUpdateIt_ThenFetchRevisions()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();
        var r1Data = (Revision: 1, CType: cType, Size: 1L);

        _logger.LogInformation("Update media");
        await using var stream2 = new RepeatingByteStream(2, 2);
        var cType2 = "xxx/bbb";
        var newFile = _makeMediaObject(cType2, stream2);
        var updateResult = await MediaRouting.DoSubmitMediaEditForNameAsync(slug, user, newFile, stream2, false, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        updateResult.IfSome(failCode => Assert.Fail($"update failed: {failCode}"));
        var r2Data = (Revision: 2, CType:  cType2, Size: 2);

        _logger.LogInformation("Fetch revision metadata");
        var meta = await MediaRouting.DoGetManagePageForNameAndPermissionAsync(name, new PostTags(), cToken, dbContext,
            TestContext.Current.CancellationToken);
        var manageStats = meta.RequireSuccess(_logger, "manage");
        Assert.Equal(2, manageStats.Size);
        Assert.Equal(3, manageStats.TotalSize);
        var stats = manageStats.Revisions
            .OfType<Revision>()
            .Select(r => (Revision: r.Number, CType: r.ContentType, Size: r.Size))
            .ToList();

        var expData = new[]{r2Data, r1Data};
        Assert.Equal(expData, stats);


        _logger.LogInformation("Fetch revisions");
        var streamResults = await AsyncEnumerable.Range(1, 2).Select(async (r, _, _) =>
        {
            var streamR = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken, new StorageConnections(dbContext),
                TestContext.Current.CancellationToken, r))
                .RequireSuccess(_logger, "fetch-media");
            await using var revStream = streamR.Item2;
            var bytes = await revStream.SaveToArrayAsync(TestContext.Current.CancellationToken);
            return bytes;
        }).ToListAsync(TestContext.Current.CancellationToken);

        var expResults = await Task.WhenAll(new[] { stream, stream2 }.Select(async s =>
        {
            s.Seekable = true;
            s.Seek(0, SeekOrigin.Begin);
            var bytes = await s.SaveToArrayAsync(TestContext.Current.CancellationToken);
            return bytes;
        }));
        Assert.Equal(expResults, streamResults);

    }

    [Fact]
    public async Task TestCreateMedia_ThenUpdateIt_EnforcesSizeLimit()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Update media");
        var len = await dbContext.GetUserMediaUploadSizeLimitAsync(user, TestContext.Current.CancellationToken);
        await using var stream2 = new RepeatingByteStream(2, len + 1);
        var cType2 = "xxx/bbb";
        var newFile = _makeMediaObject(cType2, stream2);
        var updateResult = await MediaRouting.DoSubmitMediaEditForNameAsync(slug, user, newFile, stream2, false, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        updateResult.RequireFailure(_logger, "update-media", Failure.TooLong);
    }

    [Fact]
    public async Task TestCreateMedia_ThenUpdateIt_ThenFetchIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Update media");
        await using var stream2 = new RepeatingByteStream(2, 2);
        cType = "xxx/bbb";
        var newFile = _makeMediaObject(cType, stream2);
        var updateResult = await MediaRouting.DoSubmitMediaEditForNameAsync(slug, user, newFile, stream2, false, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        updateResult.RequireSuccess(_logger, "update-media");

        _logger.LogInformation("Fetch entry");
        var fetchResult = (await MediaRouting.DoGetMediaForNameAsync(slug, cToken, new StorageConnections(dbContext),
            TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "fetch-media");
        await using var gotStream = fetchResult.Item2;
        var gotData = await gotStream.SaveToArrayAsync(TestContext.Current.CancellationToken);
        var gotCType = fetchResult.Item1.ContentType;
        var expData = await (new RepeatingByteStream(2, 2)).SaveToArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(expData, gotData);
        Assert.Equal(cType, gotCType);
    }

    [Fact]
    public async Task TestUpdateMedia_FailsForNonexistent()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var nullUser = AuthenticationExtensions.NullUser;

        _logger.LogInformation("Update media");
        await using var stream = new RepeatingByteStream(2, 2);
        var cType = "xxx/bbb";
        var newFile = _makeMediaObject(cType, stream);
        var cToken = new SharedContent.ConcurrencyToken();
        var updateResult = await MediaRouting.DoSubmitMediaEditForNameAsync(IMPOSSIBLE_SLUG, nullUser, newFile, stream, false, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        updateResult.RequireFailure(_logger, "update-media", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreateMedia_ThenUpdateIt_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions to increment permissions version on db side");
        (await MediaRouting.DoSubmitChangeTagsForNameAsync(slug, uid, new SetTags(new PostTags(PostVisibility.Unlisted)), cToken,
                dbContext, TestContext.Current.CancellationToken))
            .IfSome(f => Assert.Fail($"chperm: {f}"));

        _logger.LogInformation("Attempt to update media");
        await using var stream2 = new RepeatingByteStream(2, 2);
        var cType2 = "xxx/bbb";
        var newFile = _makeMediaObject(cType2, stream2);
        var updateResult = await MediaRouting.DoSubmitMediaEditForNameAsync(slug, user, newFile, stream2, false, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        updateResult.RequireFailure(_logger, "update-media", Failure.Conflict);
    }

    #endregion

    #region Fetch media manage page tests

    [Fact]
    public async Task TestCreateMedia_ThenFetchItsManagePage_PropagatingSuppliedPermissionValues()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Fetch manage");
        var perms = new PostTags
        {
            Tags = [":a:"]
        };
        var mResult = await MediaRouting.DoGetManagePageForNameAndPermissionAsync(slug, perms, cToken, dbContext,
            TestContext.Current.CancellationToken);
        Assert.Equal(perms, mResult.RequireSuccess(_logger, "manage").Tags);
    }
    [Fact]
    public async Task TestCreateMedia_ThenFetchItsManagePage_FetchesRevisions()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Fetch manage");
        var perms = new PostTags
        {
            Tags = [":a:"]
        };
        var mResult = await MediaRouting.DoGetManagePageForNameAndPermissionAsync(slug, perms, cToken, dbContext,
            TestContext.Current.CancellationToken);
        var stats = mResult.RequireSuccess(_logger, "manage");
        stream.Seekable = true;
        stream.Seek(0, SeekOrigin.Begin);
        Assert.Equal(stream.Length, stats.Size);
        Assert.Equal(cType, stats.ContentType);
    }

    [Fact]
    public async Task TestManagePage_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var cToken = new SharedContent.ConcurrencyToken();
        var perms = new PostTags();
        var result = await MediaRouting.DoGetManagePageForNameAndPermissionAsync(IMPOSSIBLE_SLUG, perms, cToken,
            dbContext,
            TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "manage", Failure.NotFound);
    }

    #endregion

    #region Rename media tests

    [Fact]
    public async Task TestCreateMedia_ThenRenameIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Rename entry");
        var newSlug = $"smileyX{_nextFileId}.png";
        var command = new Rename(newSlug);
        var manageResult = await MediaRouting.DoSubmitRenameForNameAsync(slug, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "rename-media");
    }

    [Fact]
    public async Task TestCreatePost_ThenRename_ThenFetchIt_FailsForOldName()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Rename media");
        var newSlug = $"smileyX{_nextFileId}.png";
        var command = new Rename(newSlug);
        var manageResult = await MediaRouting.DoSubmitRenameForNameAsync(slug, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "rename-media");

        _logger.LogInformation("Attempt to fetch by old name");
        (await MediaRouting.DoGetMediaForNameAsync(slug, cToken, new StorageConnections(dbContext),
            TestContext.Current.CancellationToken))
            .RequireFailure(_logger, "fetch-old-name", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreateMedia_ThenRenameIt_ThenFetchIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Rename media");
        var newSlug = $"smileyX{_nextFileId}.png";
        var command = new Rename(newSlug);
        var manageResult = await MediaRouting.DoSubmitRenameForNameAsync(slug, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        newSlug = manageResult.RequireSuccess(_logger, "rename");

        _logger.LogInformation("Fetch media");
        var fetchResult = (await MediaRouting.DoGetMediaForNameAsync(newSlug, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "fetch-media");
        Assert.Equal(cType, fetchResult.Item1.ContentType);
    }

    [Fact]
    public async Task TestCreateMedia_ThenCreateAnotherOne_ThenRenameWithSameNameToInvokeDuplicateResolution()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Create media 2");
        await using var stream2 = new RepeatingByteStream(1, 1);
        var file2 = _makeMediaObject(cType, stream2);
        var name2 = $"smiley{_nextFileId}.png";
        var result2 = await MediaRouting.DoSubmitMediaCreationAsync(name2, file2, stream2, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug2 = result2.RequireSuccess(_logger, "create-media");

        _logger.LogInformation("Rename media");
        var command = new Rename(slug2);
        var manageResult = await MediaRouting.DoSubmitRenameForNameAsync(slug, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        var newName = manageResult.RequireSuccess(_logger, "rename");
        // one dot for the dup resolution and one dot for the extension
        Assert.Equal(2, newName.Where(c => c == '.').Length());
    }

    [Fact]
    public async Task TestRenameMedia_AfterListingCached_RefreshesListing()
    {
        await using var dbContext = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("xxx/aaa", stream);
        var name = $"smiley{_nextFileId}.png";
        var slug = (await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
                new StorageConnections(dbContext), token))
            .RequireSuccess(_logger, "create-media");

        var utcNow = DateTime.UtcNow.AddMinutes(1);
        var before = (await MediaRouting.DoGetAllAvailableMediaEntriesForUserAsync(user, 10, utcNow, dbContext,
                token))
            .RequireSuccess(_logger, "media-listing");
        Assert.Contains(slug, before.Select(entry => entry.Slug));

        var renameTo = $"renamed{_nextFileId}.png";
        var newSlug = (await MediaRouting.DoSubmitRenameForNameAsync(slug, uid, new Rename(renameTo),
                new SharedContent.ConcurrencyToken(), dbContext, token))
            .RequireSuccess(_logger, "rename-media");

        var after = (await MediaRouting.DoGetAllAvailableMediaEntriesForUserAsync(user, 10, utcNow, dbContext,
                token))
            .RequireSuccess(_logger, "media-listing");
        Assert.Contains(newSlug, after.Select(entry => entry.Slug));
        Assert.DoesNotContain(slug, after.Select(entry => entry.Slug));
    }

    [Fact]
    public async Task TestRenameMedia_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        _logger.LogInformation("Rename entry");
        var newSlug = $"<Hello -{_nextFileId}>";
        var cToken = new SharedContent.ConcurrencyToken();
        var command = new Rename(newSlug);
        var manageResult = await MediaRouting.DoSubmitRenameForNameAsync(IMPOSSIBLE_SLUG, Guid.Empty, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "rename-media", Failure.NotFound);
    }

    #endregion

    #region Change post tags tests

    [Fact]
    public async Task TestCreateMedia_ThenMakeItUnlisted()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions");
        var command = new SetTags(new PostTags(visibility: PostVisibility.Unlisted));
        var manageResult = await MediaRouting.DoSubmitChangeTagsForNameAsync(slug, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chtag");
    }

    [Fact]
    public async Task TestCreateMedia_ThenMakeItUnlisted_ThenCheckTags()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions");
        var command = new SetTags(new PostTags(visibility: PostVisibility.Unlisted));
        var manageResult = await MediaRouting.DoSubmitChangeTagsForNameAsync(slug, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chtag");
        cToken = cToken.Next();

        _logger.LogInformation("Fetch entry public perms");
        var perms = await dbContext.GetMetadataForMediaAsync(slug, TestContext.Current.CancellationToken);
        Assert.NotNull(perms);
        Assert.Contains(RepositoryConstants.TAG_UNLISTED, perms.Value.Item1.Tags);
        Assert.Equal(cToken, perms.Value.Item2);
    }

    // currently, revoking public only does cache invalidation but leave it in unit tests for branch coverage
    [Fact]
    public async Task TestCreateMedia_ThenMakeItUnlisted_ThenMakeItPrivateAgain()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions");
        var command = new SetTags(new PostTags(visibility: PostVisibility.Unlisted));
        var manageResult = await MediaRouting.DoSubmitChangeTagsForNameAsync(slug, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chtag");
        cToken = cToken.Next();

        _logger.LogInformation("Change permissions back");
        command = new SetTags(new PostTags());
        manageResult = await MediaRouting.DoSubmitChangeTagsForNameAsync(slug, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chtag");
    }

    [Fact]
    public async Task TestChangeMediaTags_ThenListingCountsMetadataRevision()
    {
        await using var dbContext = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("xxx/aaa", stream);
        var name = $"smiley{_nextFileId}.png";
        var slug = (await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
                new StorageConnections(dbContext), token))
            .RequireSuccess(_logger, "create-media");

        var command = new SetTags(new PostTags(visibility: PostVisibility.Unlisted));
        (await MediaRouting.DoSubmitChangeTagsForNameAsync(slug, uid, command,
                new SharedContent.ConcurrencyToken(), dbContext, token))
            .RequireSuccess(_logger, "chtag");

        var entries = (await MediaRouting.DoGetAllAvailableMediaEntriesForUserAsync(user, 10,
                DateTime.UtcNow.AddMinutes(1), dbContext, token))
            .RequireSuccess(_logger, "media-listing");
        var entry = entries.Single(entry => entry.Slug == slug);
        Assert.Equal(2, entry.RevisionCount);
        Assert.Equal(1, entry.TotalSize);
    }

    [Fact]
    public async Task TestChangeMediaPermissions_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        var cToken = new SharedContent.ConcurrencyToken();
        var command = new SetTags(new PostTags());
        var manageResult = await MediaRouting.DoSubmitChangeTagsForNameAsync(IMPOSSIBLE_SLUG, Guid.Empty, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "chtag", Failure.NotFound);
    }


    [Fact]
    public async Task TestCreatePost_ThenSetTags_ThenFilterByExtraTags()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        IList<string> auxTags = ["X"];

        _logger.LogInformation("Create posts and apply permissions");
        var entries = await AsyncEnumerable.Range(0, 2).Select(async (i, _, _) =>
        {
            await using var stream = new RepeatingByteStream(1, 1);
            var cType = "xxx/aaa";
            var file = _makeMediaObject(cType, stream);
            var name = $"smiley{_nextFileId}.png";
            var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
                new StorageConnections(dbContext), TestContext.Current.CancellationToken);
            var inserted = result.RequireSuccess(_logger, "create-media");
            var cToken = new SharedContent.ConcurrencyToken();

            if (i % 2 == 1)
            {
                _logger.LogInformation("Change tags");
                var command = new SetTags(new PostTags { Tags = auxTags });
                var manageResult = await MediaRouting.DoSubmitChangeTagsForNameAsync(inserted, uid, command, cToken,
                    dbContext, TestContext.Current.CancellationToken);
                manageResult.RequireSuccess(_logger, "chtag");
            }

            return inserted;
        }).ToListAsync(TestContext.Current.CancellationToken);

        _logger.LogInformation("Fetch listing");
        var utcNow = DateTime.UtcNow;
        var entryTitles =
            (await MediaRouting.DoGetAllAvailableMediaEntriesForUserAsync(user, 1, utcNow, dbContext,
                TestContext.Current.CancellationToken, auxTags))
            .RequireSuccess(_logger, "media-listing")
            .Select(entry => entry.Slug)
            .ToList();
        Assert.Contains(entries[1], entryTitles);
        Assert.DoesNotContain(entries[0], entryTitles);
    }
    #endregion

    #region Change post author tests

    [Fact]
    public async Task TestCreateMedia_ThenChangeAuthor()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var (email2, _) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change entry author");
        var command = new SetAuthor(email2);
        var manageResult = await MediaRouting.DoSubmitSetAuthorForNameAsync(slug, uid, false, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chauthor");
    }

    [Fact]
    public async Task TestCreateMedia_ThenChangeAuthor_ThenCheckPermissions()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var (email2, uid2) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change entry author");
        var command = new SetAuthor(email2);
        var manageResult = await MediaRouting.DoSubmitSetAuthorForNameAsync(slug, uid, false, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.Match(
            newName => _logger.LogInformation("change author success: {newName}", newName),
            failCode => Assert.Fail($"change author failed: {failCode}"));
        cToken = cToken.Next();

        _logger.LogInformation("Fetch entry perms");
        var perms = await dbContext.GetMetadataForMediaAsync(slug, TestContext.Current.CancellationToken);
        Assert.NotNull(perms);
        Assert.Equal(uid2.RequireUid(), perms?.Item1.AuthorId);
    }

    [Fact]
    public async Task TestChangeMediaAuthor_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        _logger.LogInformation("Attempt to set author");
        var cToken = new SharedContent.ConcurrencyToken();
        var command = new SetAuthor("-");
        var manageResult = await MediaRouting.DoSubmitSetAuthorForNameAsync(IMPOSSIBLE_SLUG, Guid.Empty, false,
            command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "chauthor", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreatePost_ThenChangeAuthor_FailsForInvalidNewAuthor()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Attempt to change entry author");
        var command = new SetAuthor("-");
        var manageResult = await MediaRouting.DoSubmitSetAuthorForNameAsync(slug, uid, false, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "chauthor", Failure.NotFound);
    }

    #endregion

    #region Mixed revision types

    [MemberData(nameof(PostApi.RevisionSequencePermutations), MemberType = typeof(PostApi))]
    [Theory]
    public async Task TestCreatePost_ThenPerformMixedOperationsToGetPolymorphicRevisionHistory(
        IList<PostApi.RevisionType> revisionSequence)
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        // the first revision in the sequence is the create-post one
        PostApi.RevisionType[] seq = [default, ..revisionSequence];

        var baseContext = new PostApi.RevisionMakerContextForApitest<Routing>(_logger, dbContext, rLogger, _cache);

        await Post.ApiTests.PolymorphicRevisionHistoryWorker(baseContext, CreateNextUser, MakeMediaRevision, seq,
            FetchPostRevisionMetadata, CompareTypeAndBaseMetadataEquality);
        return;

        async Task<(string, PostApi.IRevisionMakerUserSession)> CreateNextUser(PostApi.IRevisionMakerContext ctx)
        {
            var context = (PostApi.RevisionMakerContextForApitest<Routing>)ctx;
            var (email, user) = await _nextUserAsync(context.DbContext);
            var userSession = new PostApi.RevisionMakerApitestUserContext
            {
                User = user,
                CTokenRef = RefBox.Create(new SharedContent.ConcurrencyToken())
            } as PostApi.IRevisionMakerUserSession;
            return (email, userSession);
        }

        async Task<IRevision> MakeMediaRevision(PostApi.RevisionMakerSession sess, PostApi.RevisionType revT,
            int revIdx)
        {
            var (logger, dbContext, rLogger, cache) = (PostApi.RevisionMakerContextForApitest<Routing>)sess.Context;
            var (user, cTokenRef) = (PostApi.RevisionMakerApitestUserContext)sess.UserSession;
            var uid = user.RequireUid();
            var userEmail = sess.UserEmail;
            var slugRef = sess.SlugRef;

            if (revIdx == 0)
            {
                logger.LogInformation("Create media");
                await using var stream = new RepeatingByteStream(1, 1);
                var cType = "xxx/aaa";
                var file = _makeMediaObject(cType, stream);
                var name = $"smiley{_nextFileId}.png";
                var insertResult = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
                    new StorageConnections(dbContext), TestContext.Current.CancellationToken);
                slugRef.Value = insertResult.RequireSuccess(logger, "create-media");
                return new Revision
                {
                    AuthorHandle = userEmail,
                    Number = 1
                };
            }

            var slug = slugRef.AssertedValue(string.IsNullOrEmpty, invert: true);
            switch (revT)
            {
                case PostApi.RevisionType.Content:
                {
                    logger.LogInformation("Update media");
                    await using var stream2 = new RepeatingByteStream(2, 2);
                    var cType = "xxx/bbb";
                    var newFile = _makeMediaObject(cType, stream2);
                    var updateResult = await MediaRouting.DoSubmitMediaEditForNameAsync(slug, user, newFile, stream2, false,
                        cTokenRef.Value, new StorageConnections(dbContext),
                            TestContext.Current.CancellationToken);
                    updateResult.RequireSuccess(logger, $"update-media r{revIdx}");
                    return new Revision
                    {
                        AuthorHandle = userEmail,
                        Number = revIdx + 1
                    };
                }
                case PostApi.RevisionType.Tag:
                    var tags = new PostTags { Tags = [$"r{revIdx}"] };
                    var tagsResult = await MediaRouting.DoSubmitChangeTagsForNameAsync(slug, uid, new SetTags(tags),
                        cTokenRef.Value, dbContext, TestContext.Current.CancellationToken);
                    tagsResult.RequireSuccess(logger, $"update-tags r{revIdx}");
                    cTokenRef.Value = cTokenRef.Value.Next();
                    return new TagRevision
                    {
                        AuthorHandle = userEmail,
                        Number = revIdx + 1
                    };
            }

            throw new ArgumentOutOfRangeException(nameof(revT), revT, "unhandled case");
        }

        async Task<IEnumerable<IRevision>> FetchPostRevisionMetadata(Post.ApiTests.RevisionMakerSession sess)
        {
            var slug = sess.SlugRef.Value;
            var (_, dbContext, _, cache) = (PostApi.RevisionMakerContextForApitest<Routing>)sess.Context;
            var userSession = (PostApi.RevisionMakerApitestUserContext)sess.UserSession;
            var cToken = userSession.CTokenRef.Value;

            var page = await MediaRouting.DoGetManagePageForNameAndPermissionAsync(slug, default, cToken,
                dbContext, TestContext.Current.CancellationToken);
            return page.Match(meta => meta.Revisions, f => throw new InvalidOperationException($"manage failed: {f}"));
        }

        static bool CompareTypeAndBaseMetadataEquality(IRevision x, IRevision y)
            => x.Number.Equals(y.Number)
               && x.AuthorHandle.Equals(y.AuthorHandle)
               && x.GetType() == y.GetType();
    }


    #endregion

    #region Delete post tests

    [Fact]
    public async Task TestCreateMedia_ThenDeleteIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        // fetch ID before delete so we can confirm delete on DB side
        var mediaId = await dbContext.Media
            .Where(p => p.Slug == slug)
            .Select(p => p.Id)
            .SingleAsync(TestContext.Current.CancellationToken);

        _logger.LogInformation("Delete media");
        var manageResult = await MediaRouting.DoDeleteMediumAsync(slug, false, uid, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "delete");
        Assert.Equal(Guid.Empty, await dbContext.Media
            .Where(p => p.Id == mediaId)
            .Select(p => p.Id)
            .FirstOrDefaultAsync(TestContext.Current.CancellationToken)
        );
        var revIds = await dbContext.MediaRevisions
            .Where(r => r.MediaId == mediaId)
            .Select(r => r.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Empty(revIds);
    }

    [Fact]
    public async Task TestCreateMedia_ThenDelete_ThenFetchItFails()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var cType = "xxx/aaa";
        var file = _makeMediaObject(cType, stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Delete media");
        var manageResult = await MediaRouting.DoDeleteMediumAsync(slug, false, uid, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "delete");

        var fetchResult = await MediaRouting.DoGetMediaForNameAsync(slug, cToken, new StorageConnections(dbContext),
            TestContext.Current.CancellationToken);
        fetchResult.RequireFailure(_logger, "fetch-media", Failure.NotFound);
    }

    [Fact]
    public async Task TestDeleteMedia_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        _logger.LogInformation("Delete media");
        var cToken = new SharedContent.ConcurrencyToken();
        var manageResult = await MediaRouting.DoDeleteMediumAsync(IMPOSSIBLE_SLUG, false, Guid.Empty, cToken,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "delete-media", Failure.NotFound);
    }

    #endregion

    #region optimistic concurrency conflict recovery

    private static TestEndpointFilterInvocationContext _makeFilterContext(string method, string slug,
        ClaimsPrincipal user)
    {
        var http = new DefaultHttpContext { User = user };
        http.Request.Method = method;
        http.Request.RouteValues["name"] = slug;
        return new TestEndpointFilterInvocationContext(http);
    }

    [Fact]
    public async Task TestManageAfterOutOfBandUpdate_ThroughAccessFilter_Recovers()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("a/a", stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");

        // Prime access-media/{slug} with the current pver, then advance pver behind the server's back.
        var config = CsSsg.Src.Media.FilterConfigurationExtensions.ContentAccessFilterConfig;
        var filter = new ContentAccessPermissionFilter(
            _loggerFactory.CreateLogger<ContentAccessPermissionFilter>(), _cache, dbContext);
        var primed = await filter.GetPermissionsAsync(config, slug, user, TestContext.Current.CancellationToken);
        var staleToken = primed.Match(p => p.Item3.Value,
            () => throw new InvalidOperationException("expected permissions"));

        _logger.LogInformation("Advance pver out-of-band");
        await dbContext.Media
            .Where(m => m.Slug == slug)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.PVer, m => m.PVer + 1),
                TestContext.Current.CancellationToken);
        dbContext.ChangeTracker.Clear();
        var freshToken = await dbContext.Media
            .Where(m => m.Slug == slug)
            .Select(m => m.PVer)
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(staleToken + 1, freshToken);

        var context = _makeFilterContext(HttpMethods.Get, slug, user);
        await config.InvokeAsync(context, _ => ValueTask.FromResult<object?>(null));

        var seenTokens = new List<int>();
        var handlerCalls = 0;
        async ValueTask<object?> Next(EndpointFilterInvocationContext c)
        {
            handlerCalls++;
            var cToken = c.HttpContext.RequireConcurrencyToken();
            seenTokens.Add(cToken.Value);
            var stats = await MediaRouting.DoGetManagePageForNameAndPermissionAsync(slug, new PostTags(), cToken,
                dbContext, TestContext.Current.CancellationToken);
            return stats.Match<IResult>(s => TypedResults.Ok(s), FailureExtensions.AsResult);
        }

        var filterResult = await filter.InvokeAsync(context, Next);

        Assert.Multiple(
            () => Assert.Equal(2, handlerCalls),
            () => Assert.Equal([staleToken, staleToken + 1], seenTokens),
            () => Assert.IsType<Ok<CsSsg.Src.Media.Stats>>(filterResult)
        );
    }

    [Fact]
    public async Task TestManageAfterOutOfBandDelete_ThroughStaleAccessCache_ReturnsNotFound()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("a/a", stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");

        var config = CsSsg.Src.Media.FilterConfigurationExtensions.ContentAccessFilterConfig;
        var filter = new ContentAccessPermissionFilter(
            _loggerFactory.CreateLogger<ContentAccessPermissionFilter>(), _cache, dbContext);

        _logger.LogInformation("Prime access cache");
        var primed = await filter.GetPermissionsAsync(config, slug, user, TestContext.Current.CancellationToken);
        Assert.True(primed.IsSome);

        // Delete without going through DoDeleteMediumAsync: that would invalidate access-media/{slug}, which is
        // exactly the stale state a concurrent delete leaves for a request that already passed the filter.
        _logger.LogInformation("Delete media out-of-band without invalidating the access cache");
        dbContext.ChangeTracker.Clear();
        await dbContext.Media.Where(m => m.Slug == slug).ExecuteDeleteAsync(TestContext.Current.CancellationToken);

        // the stale access entry still lets the request through the filter
        var stalePermissions = await filter.GetPermissionsAsync(config, slug, user,
            TestContext.Current.CancellationToken);
        Assert.True(stalePermissions.IsSome);

        var context = _makeFilterContext(HttpMethods.Get, slug, user);
        await config.InvokeAsync(context, _ => ValueTask.FromResult<object?>(null));
        var handlerCalls = 0;
        async ValueTask<object?> Next(EndpointFilterInvocationContext c)
        {
            handlerCalls++;
            var cToken = c.HttpContext.RequireConcurrencyToken();
            var stats = await MediaRouting.DoGetManagePageForNameAndPermissionAsync(slug, new PostTags(), cToken,
                dbContext, TestContext.Current.CancellationToken);
            return stats.Match<IResult>(s => TypedResults.Ok(s), FailureExtensions.AsResult);
        }

        var filterResult = await filter.InvokeAsync(context, Next);

        Assert.Multiple(
            () => Assert.Equal(1, handlerCalls), // no conflict, so no retry
            () => Assert.IsType<NotFound>(filterResult)
        );
    }

    [Fact]
    public async Task TestManageAfterOutOfBandDelete_WithColdAccessCache_FilterShortCircuits()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create media");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = _makeMediaObject("a/a", stream);
        var name = $"smiley{_nextFileId}.png";
        var result = await MediaRouting.DoSubmitMediaCreationAsync(name, file, stream, user,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-media");

        _logger.LogInformation("Delete media out-of-band before priming the access cache");
        dbContext.ChangeTracker.Clear();
        await dbContext.Media.Where(m => m.Slug == slug).ExecuteDeleteAsync(TestContext.Current.CancellationToken);

        var config = CsSsg.Src.Media.FilterConfigurationExtensions.ContentAccessFilterConfig;
        var filter = new ContentAccessPermissionFilter(
            _loggerFactory.CreateLogger<ContentAccessPermissionFilter>(), _cache, dbContext);
        var context = _makeFilterContext(HttpMethods.Get, slug, user);
        await config.InvokeAsync(context, _ => ValueTask.FromResult<object?>(null));
        var handlerCalls = 0;
        async ValueTask<object?> Next(EndpointFilterInvocationContext c)
        {
            handlerCalls++;
            return TypedResults.Ok();
        }

        var filterResult = await filter.InvokeAsync(context, Next);

        Assert.Multiple(
            () => Assert.Equal(0, handlerCalls),
            () => Assert.IsType<NotFound>(filterResult)
        );
    }

    #endregion
}
