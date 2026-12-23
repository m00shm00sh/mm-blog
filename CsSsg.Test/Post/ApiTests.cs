using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using LanguageExt;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MoreLinq;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.Post;
using RepositoryConstants = CsSsg.Src.Post.RepositoryConstants;
using RepositorySupport = CsSsg.Src.Post.RepositorySupport;
using static CsSsg.Src.Post.IManageCommand;
using IRevision = CsSsg.Src.Post.IRevisionWithAuthor;
using static CsSsg.Src.Post.RoutingExtensions;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;
using static CsSsg.Src.User.RoutingExtensions;

using CsSsg.Test.Fixtures;
using CsSsg.Test.SharedTypes;
using CsSsg.Test.User;

namespace CsSsg.Test.Post;

public partial class ApiTests : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>
{
    #region Create post tests

    [Fact]
    public async Task TestCreatePost()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-post");

        var postId = await dbContext.Posts
            .Where(p => p.Slug == slug)
            .Select(p => p.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
        _ = await dbContext.PostRevisions
            .Where(r => r.PostId == postId)
            .SingleAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TestCreatePost_ResolvesInsertDuplicates()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var slug1 = result.RequireSuccess(_logger, "create-post");
        result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var slug2 = result.RequireSuccess(_logger, "create-post");

        Assert.NotEqual(slug1, slug2);

        // the database resolves the conflict with a version 7 UUID suffix
        var suffix = slug2[(slug2.LastIndexOf('.') + 1)..];
        Assert.Matches("^[0-9a-f]{32}$", suffix);
        Assert.Equal('7', suffix[12]);

        var slugs = new[] { slug1, slug2 } as IEnumerable<string>;

        var postIds = await dbContext.Posts
            .Where(p => slugs.Contains(p.Slug))
            .Select(p => p.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, postIds.Count);
        var revIds = await dbContext.PostRevisions
            .Where(r => postIds.Contains(r.PostId))
            .Select(r => r.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, revIds.Count);
    }

    [Fact]
    public async Task TestCreatePost_ConcurrentIdenticalSlugs_ResolveWithoutConflict()
    {
        await using var dbContext1 = _contextFactory();
        await using var dbContext2 = _contextFactory();
        var (_, user) = await _nextUserAsync(dbContext1);
        var uid = user.RequireUid();

        var post = new Contents($"Hello concurrent {_nextPostId}", "# World");
        var token = TestContext.Current.CancellationToken;

        _logger.LogInformation("Create the same slug through two database contexts");
        var results = await Task.WhenAll(
            dbContext1.CreateContentAsync(uid, post, token),
            dbContext2.CreateContentAsync(uid, post, token));

        var slug1 = results[0].RequireSuccess(_logger, "create-post-1").InsertedName;
        var slug2 = results[1].RequireSuccess(_logger, "create-post-2").InsertedName;
        Assert.NotEqual(slug1, slug2);

        var storedSlugs = await dbContext1.Posts
            .Where(p => p.Slug == slug1 || p.Slug == slug2)
            .Select(p => p.Slug)
            .ToListAsync(token);
        Assert.Equal(2, storedSlugs.Count);
    }

    [Fact]
    public async Task TestCreatePost_ThenFetchRenderedEntry()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-post");

        _logger.LogInformation("Fetch entry");
        var cToken = new SharedContent.ConcurrencyToken();
        var entry = await PostRouting.DoGetRenderedBlogEntryForNameAsync(inserted, cToken, dbContext,
            TestContext.Current.CancellationToken);
        entry.IfLeft(f => Assert.Fail($"failed to fetch: {f}"));
    }

    [InlineData(-1)]
    [InlineData(2)]
    [Theory]
    public async Task TestCreatePost_ThenFetchRenderedEntry_FailsForInvalidRevision(int revNum)
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-post");

        _logger.LogInformation("Attempt to fetch invalid revision");
        var cToken = new SharedContent.ConcurrencyToken();
        var entry = await PostRouting.FetchMarkdownAsync(inserted, cToken, dbContext,
            TestContext.Current.CancellationToken, revNum);
        entry.IfRight(_ => Assert.Fail("expected to fail"));
    }

    [Fact]
    public async Task TestCreatePosts_ThenCheckListingFlags()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user1) = await _nextUserAsync(dbContext);
        var (_, user2) = await _nextUserAsync(dbContext);
        var nullUser = AuthenticationExtensions.NullUser;

        var entries = await AsyncEnumerable.Range(0, 4).Select(async (i, _, _) =>
        {
            var doPublic = (i & 1) != 0;
            var whichUid = ((i & 2) == 0 ? user1 : user2).RequireUid();
            _logger.LogInformation("post {}: create", i);
            var post = new Contents($"Hello {_nextPostId}", "# World");
            var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, whichUid, dbContext,
                TestContext.Current.CancellationToken);
            var slug = result.RequireSuccess(_logger, "create-post");
            var cToken = new SharedContent.ConcurrencyToken();

            _logger.LogInformation("post {}: chtag", i);
            if (doPublic)
                await _changePostTagsAsync(slug, whichUid, cToken, dbContext, rLogger);

            return new { slug, post };
        }).ToListAsync(TestContext.Current.CancellationToken);
        var allSlugs = entries.Select(e => e.slug).ToList();
        var utcNow = DateTime.UtcNow;

        _logger.LogInformation("slugs: {}", string.Join(" ", allSlugs));

        var flags_dfl = default(RepositorySupport.ListingFilter);
        var flags_uo = RepositorySupport.ListingFilter.UserOnly;
        var flags_tags = RepositorySupport.ListingFilter.Tags;
        var flags_uo_tags = flags_uo | flags_tags;


        var tab = new[]
        {
            new { name = "u1_uo_tag", expIndices = new[] { 1 }, user = user1, flags = flags_uo_tags },
            new { name = "u1_uo", expIndices = new[] { 0, 1 }, user = user1, flags = flags_uo },
            new { name = "u1_dfl", expIndices = new[] { 0, 1, 3 }, user = user1, flags = flags_dfl },
            new { name = "u2_uo_tag", expIndices = new[] { 3 }, user = user2, flags = flags_uo_tags },
            new { name = "u2_uo", expIndices = new[] { 2, 3 }, user = user2, flags = flags_uo },
            new { name = "u2_dfl", expIndices = new[] { 1, 2, 3 }, user = user2, flags = flags_dfl },
            new { name = "null_uo", expIndices = new int[] { }, user = nullUser, flags = flags_uo },
            new { name = "null_tag", expIndices = new[] { 1, 3 }, user = nullUser, flags = flags_tags },
            // this should produce the same sequence as null_p
            new { name = "null_dfl", expIndices = new[] { 1, 3 }, user = nullUser, flags = flags_dfl },
        };

        await Assert.AllAsync(tab, async arg =>
        {
            // Assert.AllAsync has a `foreach () { await }` so we don't need a critical section here
            var got = (await PostRouting.DoGetAllAvailableBlogEntriesAsync(arg.user, arg.flags, tab.Length, utcNow,
                    dbContext, TestContext.Current.CancellationToken))
                .Select(entry => entry.Slug)
                .Where(allSlugs.Contains);
            var exp = allSlugs.SelectIndices(arg.expIndices);
            Assert.Equal(exp.Order(), got.Order());
        });
    }

    public static IList<object[]> InvalidContentTitles =
    [
        ["--", Failure.Conflict], // resolves to ""
        ["-", Failure.Conflict], // resolves to ""
        ["", Failure.Conflict],
        [new string('a', 255), Failure.TooLong] // the current TITLE_MAXLEN is 250
    ];

    [Theory]
    [MemberData(nameof(InvalidContentTitles))]
    public async Task TestCreatePost_FailsForEmptyTitle(string newTitle, object /* Failure */ expFailCode)
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents(newTitle, "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "insert", (Failure)expFailCode);
    }

    [Fact]
    public async Task TestCreatePost_FailsForInvalidUser()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        _logger.LogInformation("Create post");
        var post = new Contents($"hello {_nextPostId}", "world");
        var badUid = Guid.Empty;
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, badUid, dbContext,
            TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "create-post", Failure.NotPermitted);
    }

    [Fact]
    public async Task TestCreatePost_ThenFetchRenderedEntry_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-post");

        _logger.LogInformation("Change permissions to increment permissions version on db side");
        var cToken = new SharedContent.ConcurrencyToken();
        await _changePostTagsAsync(inserted, uid, cToken, dbContext, rLogger);

        _logger.LogInformation("Fetch entry");
        var entry = await PostRouting.DoGetRenderedBlogEntryForNameAsync(inserted, cToken, dbContext,
            TestContext.Current.CancellationToken);
        entry.IfRight(_ => Assert.Fail("got content but shouldn't've"));
    }

    #endregion

    #region Fetch post tests

    [Fact]
    public async Task TestFetchEntry_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var cToken = new SharedContent.ConcurrencyToken();
        var entry = await PostRouting.DoGetRenderedBlogEntryForNameAsync(IMPOSSIBLE_SLUG, cToken, dbContext,
            TestContext.Current.CancellationToken);
        entry.IfRight(_ => Assert.Fail("got content but shouldn't've"));
    }

    #endregion

    #region Update post tests

    [Fact]
    public async Task TestCreatePost_ThenUpdateIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();


        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var slug = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Update post");
        var newContents = new Contents($"Goodbye {_nextPostId}", "# Planet");
        var updateResult = await PostRouting.DoSubmitBlogEntryEditForNameAsync(slug, uid, newContents, false, cToken,
            dbContext, TestContext.Current.CancellationToken);
        updateResult.IfSome(failCode => Assert.Fail($"update failed: {failCode}"));

        var postId = await dbContext.Posts
            .Where(p => p.Slug == slug)
            .Select(p => p.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
        var revIds = await dbContext.PostRevisions
            .Where(r => r.PostId == postId)
            .Select(r => r.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, revIds.Count);
    }

    [Fact]
    public async Task TestCreatePost_ThenUpdateIt_ThenFetchRenderedEntry()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var slug = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Update post");
        // change not just the body but the title too to ensure the slug doesn't change on update
        var newContents = new Contents($"Goodbye {_nextPostId}", "# Planet");
        var updateResult = await PostRouting.DoSubmitBlogEntryEditForNameAsync(slug, uid, newContents, false, cToken,
            dbContext, TestContext.Current.CancellationToken);
        updateResult.IfSome(failCode => Assert.Fail($"update failed: {failCode}"));

        _logger.LogInformation("Fetch entry");
        // cTok only changes on permission update so no need to increment it for normal update
        var entry = await PostRouting.DoGetRenderedBlogEntryForNameAsync(slug, cToken, dbContext,
            TestContext.Current.CancellationToken);
        entry.Match(
            contents =>
            {
                var title = contents.Title;
                Assert.DoesNotContain("Hello", title);
                Assert.Contains("Goodbye", title);
            },
            f => Assert.Fail($"failed to fetch: {f}")
        );
    }

    [Fact]
    public async Task TestCreatePost_ThenUpdateIt_ThenFetchRevisions()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var slug = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();
        var r1Lengths = (Revision: 1, Title: post.Title.Length, Body: post.Body.Length);

        _logger.LogInformation("Update post");
        // change not just the body but the title too to ensure the slug doesn't change on update
        var newContents = new Contents($"Goodbye {_nextPostId}", "# Planet");
        var updateResult = await PostRouting.DoSubmitBlogEntryEditForNameAsync(slug, uid, newContents, false, cToken,
            dbContext, TestContext.Current.CancellationToken);
        updateResult.IfSome(failCode => Assert.Fail($"update failed: {failCode}"));
        var r2Lengths = (Revision: 2, Title: newContents.Title.Length, Body: newContents.Body.Length);

        _logger.LogInformation("Fetch revision summaries");
        var revsResult = await PostRouting.DoGetRevisionsForContentAsync(slug, cToken, dbContext,
            TestContext.Current.CancellationToken);
        var revs = revsResult.RequireSuccess(_logger, "fetch-revisions");

        var revMeta = revs
            .OfType<Revision>()
            .Select(r => (Revison: r.Number, Title: r.Title.Length, Body: r.ContentLength));
        var exp = new[] { r2Lengths, r1Lengths }.AsEnumerable();
        Assert.Equal(exp, revMeta);

        _logger.LogInformation("Fetch revision data");
        var revContents = await AsyncEnumerable.Range(1, 2).Select(async (r, _, _) =>
                (await PostRouting.FetchMarkdownAsync(slug, cToken, dbContext, TestContext.Current.CancellationToken,
                    r))
                .Match(c => c,
                    f => throw new InvalidOperationException($"rev {r} fetch failed: {f}")
                ))
            .ToListAsync(TestContext.Current.CancellationToken);
        var expRevContents = new[] { post, newContents };
        // FetchMarkdownAsync now returns PostContents (a Contents subclass); compare only the Contents part
        var actualRevContents = revContents.Select(c => new Contents(c.Title, c.Body, c.LastModified));
        Assert.Equal(expRevContents, actualRevContents, ContentsEqualityComparer.Instance);
    }

    [Fact]
    public async Task TestUpdatePost_FailsForNonexistent()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Update post");
        var newContents = new Contents($"Goodbye {_nextPostId}", "# Planet");
        var updateResult = await PostRouting.DoSubmitBlogEntryEditForNameAsync(IMPOSSIBLE_SLUG, Guid.Empty,
            newContents, false,
            cToken, dbContext, TestContext.Current.CancellationToken);
        updateResult.RequireFailure(_logger, "update", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreatePost_ThenUpdateIt_FailsForConcurrenyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var slug = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions to increment permissions version on db side");
        await _changePostTagsAsync(slug, uid, cToken, dbContext, rLogger);

        _logger.LogInformation("Update post");
        var newContents = new Contents($"Goodbye {_nextPostId}", "# Planet");
        var updateResult = await PostRouting.DoSubmitBlogEntryEditForNameAsync(slug, uid, newContents, false, cToken,
            dbContext, TestContext.Current.CancellationToken);
        updateResult.RequireFailure(_logger, "update", Failure.Conflict);
    }

    #endregion


    #region Fetch post manage page tests

    [Fact]
    public async Task TestCreatePost_ThenFetchItsManagePage_PropagatingSuppliedPermissionValues()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        var perms = new PostTags
        {
            Visibility = PostVisibility.Public // this contradicts defaults but is useful for verifying propagation
        };
        var mResult = await PostRouting.DoGetManagePageForNameAndPermissionAsync(inserted, perms, cToken,
            dbContext, TestContext.Current.CancellationToken);
        Assert.Equal(perms, mResult.RequireSuccess(_logger, "manage").Tags);
    }

    [Fact]
    public async Task TestCreatePost_ThenFetchItsManagePage_FetchesRevisions()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        var perms = new PostTags
        {
            Visibility = PostVisibility.Public // this contradicts defaults but is useful for verifying propagation
        };
        var mResult = await PostRouting.DoGetManagePageForNameAndPermissionAsync(inserted, perms, cToken,
            dbContext, TestContext.Current.CancellationToken);

        // reminder: revision fetch has order by descending
        var lastRev = mResult.RequireSuccess(_logger, "manage").Revisions.OfType<Revision>().First();
        Assert.Equal(post.Title, lastRev.Title);
        Assert.Equal(post.Body.Length, lastRev.ContentLength);
    }

    [Fact]
    public async Task TestManagePage_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var cToken = new SharedContent.ConcurrencyToken();
        var perms = new IManageCommand.PostTags();
        var result = await PostRouting.DoGetManagePageForNameAndPermissionAsync(IMPOSSIBLE_SLUG, perms, cToken,
            dbContext, TestContext.Current.CancellationToken);
        result.RequireFailure(_logger, "manage", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreatePost_ThenFetchItsManagePage_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions to increment permissions version on db side");
        await _changePostTagsAsync(inserted, uid, cToken, dbContext, rLogger);

        var perms = new PostTags();
        var manageResult = await PostRouting.DoGetManagePageForNameAndPermissionAsync(inserted, perms, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "manage", Failure.Conflict);
    }

    #endregion

    #region Rename post tests

    [Fact]
    public async Task TestCreatePost_ThenRenameIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Rename entry");
        var newSlug = $"<Hello -{_nextPostId}>";
        var command = new IManageCommand.Rename(newSlug);
        var manageResult = await PostRouting.DoSubmitRenameForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "rename");
    }

    [Fact]
    public async Task TestCreatePost_ThenRename_ThenFetchIt_FailsForOldName()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Rename entry");
        var newSlug = $"<Hello -{_nextPostId}>";
        var command = new IManageCommand.Rename(newSlug);
        var manageResult = await PostRouting.DoSubmitRenameForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "rename");

        _logger.LogInformation("Attempt to fetch old entry");
        var entry = await PostRouting.DoGetRenderedBlogEntryForNameAsync(inserted, cToken, dbContext,
            TestContext.Current.CancellationToken);
        entry.IfRight(_ => Assert.Fail("fetched by old name without error"));
    }

    [Fact]
    public async Task TestCreatePost_ThenRenameIt_ThenFetchIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Rename entry");
        var newSlug = $"<Hello -{_nextPostId}>";
        var command = new IManageCommand.Rename(newSlug);
        var manageResult = await PostRouting.DoSubmitRenameForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        var renamed = manageResult.RequireSuccess(_logger, "rename");

        _logger.LogInformation("Fetch entry");
        var entry = await PostRouting.DoGetRenderedBlogEntryForNameAsync(renamed, cToken, dbContext,
            TestContext.Current.CancellationToken);
        entry.Match(
            contents =>
            {
                var title = contents.Title;
                Assert.Contains("Hello", title);
            },
            f => Assert.Fail($"failed to fetch: {f}")
        );
    }

    [Fact]
    public async Task TestCreatePost_ThenCreateAnotherOne_ThenRenameWithSameNameToInvokeDuplicateResolution()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Create second post");
        post = new Contents($"Hello {_nextPostId}", "# World");
        insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted2 = insertResult.RequireSuccess(_logger, "create-post");

        _logger.LogInformation("Rename entry");
        var command = new IManageCommand.Rename(inserted2);
        var manageResult = await PostRouting.DoSubmitRenameForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        var newName = manageResult.RequireSuccess(_logger, "rename");
        Assert.Contains(".", newName);
        var suffix = newName[(newName.LastIndexOf('.') + 1)..];
        Assert.Matches("^[0-9a-f]{32}$", suffix);
        Assert.Equal('7', suffix[12]);
    }

    [Fact]
    public async Task TestRenamePost_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        _logger.LogInformation("Rename entry");
        var newSlug = $"<Hello -{_nextPostId}>";
        var cToken = new SharedContent.ConcurrencyToken();
        var command = new IManageCommand.Rename(newSlug);
        var manageResult = await PostRouting.DoSubmitRenameForNameAsync(IMPOSSIBLE_SLUG, Guid.Empty, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "rename", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreatePost_ThenRename_ThenFetchIt_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions to increment permissions version on db side");
        await _changePostTagsAsync(inserted, uid, cToken, dbContext, rLogger);

        _logger.LogInformation("Attempt to rename entry");
        var newSlug = $"<Hello -{_nextPostId}>";
        var command = new Rename(newSlug);
        var manageResult = await PostRouting.DoSubmitRenameForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "rename", Failure.Conflict);
    }

    #endregion

    #region Change post tags tests

    [Fact]
    public async Task TestCreatePost_ThenMakeItPublic()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions");
        var command = new SetTags(new PostTags(visibility: PostVisibility.Public));
        var manageResult = await PostRouting.DoSubmitChangeTagsForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chtag");
    }

    [Fact]
    public async Task TestCreatePost_ThenMakeItPublic_ThenCheckPerms()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions");
        var command = new SetTags(new PostTags(visibility: PostVisibility.Public));
        var manageResult = await PostRouting.DoSubmitChangeTagsForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chtag");
        cToken = cToken.Next();

        _logger.LogInformation("Fetch entry public perms");
        var perms = await dbContext.GetPermissionsForContentAsync(inserted, TestContext.Current.CancellationToken);
        Assert.NotNull(perms);
        Assert.Contains(RepositoryConstants.TAG_PUBLIC, perms.Tags);
        Assert.Equal(cToken, perms.ConcurrencyToken);
    }

    // currently, revoking public only does cache invalidation but leave it in unit tests for branch coverage
    [Fact]
    public async Task TestCreatePost_ThenMakeItPublic_ThenMakeItPrivateAgain()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions");
        var command = new SetTags(new PostTags(visibility: PostVisibility.Public));
        var manageResult = await PostRouting.DoSubmitChangeTagsForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chtag");
        cToken = cToken.Next();

        _logger.LogInformation("Reset permissions");
        command = new SetTags(new PostTags());
        manageResult = await PostRouting.DoSubmitChangeTagsForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chtag");
        cToken = cToken.Next();

        _logger.LogInformation("Fetch entry perms");
        var perms = await dbContext.GetPermissionsForContentAsync(inserted, TestContext.Current.CancellationToken);
        Assert.NotNull(perms);
        Assert.Equal(cToken, perms.ConcurrencyToken);
    }

    [Fact]
    public async Task TestChangePostPermissions_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        var cToken = new SharedContent.ConcurrencyToken();
        var command = new SetTags(new PostTags());
        var manageResult = await PostRouting.DoSubmitChangeTagsForNameAsync(IMPOSSIBLE_SLUG, Guid.Empty, command,
            cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "chtag", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreatePost_ThenMakeItPublic_ThenMakeItPrivateAgain_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions");
        var command = new SetTags(new PostTags(visibility: PostVisibility.Public));
        var manageResult = await PostRouting.DoSubmitChangeTagsForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chtag");

        _logger.LogInformation("Attempt to reset permissions");
        command = new SetTags(new PostTags());
        manageResult = await PostRouting.DoSubmitChangeTagsForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "chtag", Failure.Conflict);
    }

    [InlineData(PostVisibility.Public, true)]
    [InlineData(PostVisibility.Unlisted, false)]
    [Theory]
    public async Task TestCreatePost_ThenChangeItsVisibility_ThenCheckListing(
        PostVisibility newVisibility, bool shouldExistInListing)
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var flag_UserTag = RepositorySupport.ListingFilter.UserOnly | RepositorySupport.ListingFilter.Tags;
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = result.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions");
        var command = new SetTags(new PostTags(visibility: newVisibility));
        var manageResult = await PostRouting.DoSubmitChangeTagsForNameAsync(inserted, uid, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chtag");

        _logger.LogInformation("Fetch public listing");
        var utcNow = DateTime.UtcNow;
        var entryTitles =
            (await PostRouting.DoGetAllAvailableBlogEntriesAsync(user, flag_UserTag, 1, utcNow, dbContext,
                TestContext.Current.CancellationToken))
            .Select(entry => entry.LatestTitle);
        if (shouldExistInListing)
            Assert.Contains(post.Title, entryTitles);
        else
            Assert.DoesNotContain(post.Title, entryTitles);
    }

    [Fact]
    public async Task TestChangeVisibility_AfterListingCached_RefreshesPublicListing()
    {
        await using var dbContext = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        var post = new Contents($"Visibility {Guid.NewGuid():N}", "# World");
        var inserted = (await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext, token))
            .RequireSuccess(_logger, "create-post");
        var utcNow = DateTime.UtcNow.AddMinutes(1);
        var flags = RepositorySupport.ListingFilter.Tags;

        var before = await PostRouting.DoGetAllAvailableBlogEntriesAsync(null, flags, 10, utcNow, dbContext,
            token);
        Assert.DoesNotContain(inserted, before.Select(entry => entry.Slug));

        var command = new SetTags(new PostTags(visibility: PostVisibility.Public));
        var manageResult = await PostRouting.DoSubmitChangeTagsForNameAsync(inserted, uid, command,
            new SharedContent.ConcurrencyToken(), dbContext, token);
        manageResult.RequireSuccess(_logger, "chtag");

        var after = await PostRouting.DoGetAllAvailableBlogEntriesAsync(null, flags, 10, utcNow, dbContext,
            token);
        Assert.Contains(inserted, after.Select(entry => entry.Slug));
    }

    [Fact]
    public async Task TestRenamePost_AfterListingCached_RefreshesListing()
    {
        await using var dbContext = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        var post = new Contents($"Rename {Guid.NewGuid():N}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext, token);
        var oldSlug = insertResult.RequireSuccess(_logger, "create-post");
        var utcNow = DateTime.UtcNow.AddMinutes(1);
        var flags = RepositorySupport.ListingFilter.UserOnly;

        var before = await PostRouting.DoGetAllAvailableBlogEntriesAsync(user, flags, 10, utcNow, dbContext,
            token);
        Assert.Contains(oldSlug, before.Select(entry => entry.Slug));

        var renameTo = $"Renamed Post {_nextPostId}";
        var renameResult = await PostRouting.DoSubmitRenameForNameAsync(oldSlug, uid,
            new IManageCommand.Rename(renameTo), new SharedContent.ConcurrencyToken(), dbContext, token);
        var newSlug = renameResult.RequireSuccess(_logger, "rename-post");

        var after = await PostRouting.DoGetAllAvailableBlogEntriesAsync(user, flags, 10, utcNow, dbContext,
            token);
        Assert.Contains(newSlug, after.Select(entry => entry.Slug));
        Assert.DoesNotContain(oldSlug, after.Select(entry => entry.Slug));
    }

    #endregion

    #region Change post author tests

    [Fact]
    public async Task TestCreatePost_ThenChangeAuthor()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        var (email2, _) = await _nextUserAsync(dbContext);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change entry author");
        var command = new IManageCommand.SetAuthor(email2);
        var manageResult = await PostRouting.DoSubmitSetAuthorForNameAsync(inserted, uid, false, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chauthor");
    }

    [Fact]
    public async Task TestCreatePost_ThenChangeAuthor_ThenCheckPermissions()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var (email2, user2) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        var uid2 = user2.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change entry author");
        var command = new IManageCommand.SetAuthor(email2);
        var manageResult = await PostRouting.DoSubmitSetAuthorForNameAsync(inserted, uid, false, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "chauthor");
        cToken = cToken.Next();

        _logger.LogInformation("Check new permissions");
        var perms = await dbContext.GetPermissionsForContentAsync(inserted, TestContext.Current.CancellationToken);
        Assert.NotNull(perms);
        Assert.Equal(uid2, perms.AuthorId);
        Assert.Equal(cToken, perms.ConcurrencyToken);
    }

    [Fact]
    public async Task TestChangeAuthor_AfterPublicListingCached_RefreshesListing()
    {
        await using var dbContext = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var (email1, user) = await _nextUserAsync(dbContext);
        var (email2, _) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        var post = new Contents($"Author {Guid.NewGuid():N}", "# World");
        var inserted = (await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext, token))
            .RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();
        var publish = new SetTags(new PostTags(visibility: PostVisibility.Public));
        (await PostRouting.DoSubmitChangeTagsForNameAsync(inserted, uid, publish, cToken, dbContext, token))
            .RequireSuccess(_logger, "chtag");

        var utcNow = DateTime.UtcNow.AddMinutes(1);
        var flags = RepositorySupport.ListingFilter.Tags;
        var before = await PostRouting.DoGetAllAvailableBlogEntriesAsync(null, flags, 10, utcNow, dbContext,
            token);
        Assert.Equal(email1, before.Single(entry => entry.Slug == inserted).AuthorHandle);

        cToken = cToken.Next();
        var command = new IManageCommand.SetAuthor(email2);
        (await PostRouting.DoSubmitSetAuthorForNameAsync(inserted, uid, true, command, cToken, dbContext, token))
            .RequireSuccess(_logger, "chauthor");

        var after = await PostRouting.DoGetAllAvailableBlogEntriesAsync(null, flags, 10, utcNow, dbContext,
            token);
        Assert.Equal(email2, after.Single(entry => entry.Slug == inserted).AuthorHandle);
    }

    [Fact]
    public async Task TestChangePostAuthor_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        _logger.LogInformation("Rename entry");
        var command = new IManageCommand.SetAuthor("-");
        var cToken = new SharedContent.ConcurrencyToken();
        var manageResult = await PostRouting.DoSubmitSetAuthorForNameAsync(IMPOSSIBLE_SLUG, Guid.Empty, false, command,
            cToken,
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

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Attempt to change entry author");
        var command = new IManageCommand.SetAuthor("-");
        var manageResult = await PostRouting.DoSubmitSetAuthorForNameAsync(inserted, uid, false, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "chauthor", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreatePost_ThenChangeAuthor_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var (u2, _) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions to increment permissions version on db side");
        await _changePostTagsAsync(inserted, uid, cToken, dbContext, rLogger);

        _logger.LogInformation("Attempt to change author");
        var command = new SetAuthor(u2);
        var manageResult = await PostRouting.DoSubmitSetAuthorForNameAsync(inserted, uid, false, command, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "chauthor", Failure.Conflict);
    }

    #endregion

    #region Delete post tests

    [Fact]
    public async Task TestDeletePost_AfterRevisionFetched_ClearsRevisionCache()
    {
        await using var dbContext = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        var post = new Contents($"Revision cache {Guid.NewGuid():N}", "# World");
        var inserted = (await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext, token))
            .RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        var cached = await PostRouting.FetchMarkdownAsync(inserted, cToken, dbContext, token, revision: 1);
        Assert.Equal(post.Body, cached.RequireSuccess(_logger, "fetch-revision").Body);

        (await PostRouting.DoDeleteBlogEntryAsync(inserted, false, uid, cToken, dbContext, token))
            .RequireSuccess(_logger, "delete");

        var after = await PostRouting.FetchMarkdownAsync(inserted, cToken, dbContext, token, revision: 1);
        after.RequireFailure(_logger, "fetch-revision", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreatePost_ThenDeleteIt()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        // fetch ID before delete so we can confirm delete on DB side
        var postId = await dbContext.Posts
            .Where(p => p.Slug == inserted)
            .Select(p => p.Id)
            .SingleAsync(TestContext.Current.CancellationToken);

        _logger.LogInformation("Delete post");
        var manageResult = await PostRouting.DoDeleteBlogEntryAsync(inserted, false, uid, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "delete");

        Assert.Equal(Guid.Empty, await dbContext.Posts
            .Where(p => p.Id == postId)
            .Select(p => p.Id)
            .FirstOrDefaultAsync(TestContext.Current.CancellationToken)
        );
        var revIds = await dbContext.PostRevisions
            .Where(r => r.PostId == postId)
            .Select(r => r.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Empty(revIds);
    }

    [Fact]
    public async Task TestCreatePost_ThenDelete_ThenFetchIt_Fails()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Delete post");
        var manageResult = await PostRouting.DoDeleteBlogEntryAsync(inserted, false, uid, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireSuccess(_logger, "delete");
        var fetchResult = await PostRouting.DoGetRenderedBlogEntryForNameAsync(inserted, cToken, dbContext,
            TestContext.Current.CancellationToken);
        fetchResult.IfRight(_ => Assert.Fail("fetch succeeded when it shouldn't've"));
    }

    [Fact]
    public async Task TestDeletePost_FailsForMissing()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        _logger.LogInformation("Delete post");
        var cToken = new SharedContent.ConcurrencyToken();
        var manageResult = await PostRouting.DoDeleteBlogEntryAsync(IMPOSSIBLE_SLUG, false, Guid.Empty, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "delete", Failure.NotFound);
    }

    [Fact]
    public async Task TestCreatePost_ThenDeleteIt_FailsForConcurrencyConflict()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var inserted = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Change permissions to increment permissions version on db side");
        await _changePostTagsAsync(inserted, uid, cToken, dbContext, rLogger);

        _logger.LogInformation("Delete post");
        var manageResult = await PostRouting.DoDeleteBlogEntryAsync(inserted, false, uid, cToken,
            dbContext, TestContext.Current.CancellationToken);
        manageResult.RequireFailure(_logger, "delete", Failure.Conflict);
    }

    #endregion

    #region Mixed revision types

    public enum RevisionType
    {
        Content,
        Tag
    }

    public static readonly TheoryData<IList<RevisionType>> RevisionSequencePermutations =
        new(Enum.GetValues<RevisionType>()
            .Repeat(2)
            .Permutations()
            .DistinctBy(static p => string.Join(',', p)));

    public interface IRevisionMakerContext;
    
    // internal because shared by Media/ApiTest
    internal readonly record struct RevisionMakerContextForApitest<TRoutingTag>(
        ILogger Logger,
        AppDbContext DbContext, ILogger<TRoutingTag> RLogger, IFusionCache Cache)
        : IRevisionMakerContext;

    public interface IRevisionMakerUserSession;

    // internal because shared by Media/ApiTest
    internal readonly record struct RevisionMakerApitestUserContext(
        ClaimsPrincipal User, RefBox<SharedContent.ConcurrencyToken> CTokenRef)
        : IRevisionMakerUserSession
    {
        public RevisionMakerApitestUserContext()
            : this(User: null!, RefBox.Create(new SharedContent.ConcurrencyToken()))
        { }
    }

    public readonly record struct RevisionMakerSession(
        ILogger Logger, IRevisionMakerContext Context,
        string UserEmail, IRevisionMakerUserSession UserSession, RefBox<string> SlugRef
    ) : IRevisionMakerUserSession
    {
        public RevisionMakerSession()
            : this(Logger: null!, Context: null!, 
                UserEmail: null!, UserSession: null!, RefBox.Create(""))
        { }
    }

    public delegate Task<(string, IRevisionMakerUserSession)> CreateNextUserAsync(IRevisionMakerContext context);
    
    public delegate Task<IRevision> MakeRevisionAsync(RevisionMakerSession sessionContext,
        RevisionType revisionType, int revisionIdx);

    public delegate Task<IEnumerable<IRevision>> FetchManagePageAsync(RevisionMakerSession sessionContext);

    [SuppressMessage("Usage", "xUnit1013:Public method should be marked as test")]
    public static async Task PolymorphicRevisionHistoryWorker(IRevisionMakerContext context,
        CreateNextUserAsync createNextUser, MakeRevisionAsync makeRevision, IList<RevisionType> revisionSequence,
        FetchManagePageAsync fetchManagePage, Func<IRevision, IRevision, bool>? equalityComparer = null!)
    {
        var (userEmail, user) = await createNextUser(context);

        // the first revision in the sequence is the create-post one
        RevisionType[] seq = [default, ..revisionSequence];

        var sessionContext = new RevisionMakerSession
        {
            Context = context,
            UserEmail = userEmail,
            UserSession = user
        };

        var expRevs = await seq.ToAsyncEnumerable().Select(async (type, revIdx, _) =>
                await makeRevision(sessionContext, type, revIdx))
            .ToListAsync(TestContext.Current.CancellationToken);
        expRevs.Reverse();

        var gotRevs = await fetchManagePage(sessionContext);

        equalityComparer ??= CompareTypeAndBaseMetadataEquality;
        
        Assert.Equal(expRevs, gotRevs, equalityComparer);
        return;
        
        static bool CompareTypeAndBaseMetadataEquality(IRevision x, IRevision y) 
            => x.Number.Equals(y.Number)
               && x.AuthorHandle.Equals(y.AuthorHandle)
               && x.GetType() == y.GetType();
    }


    [MemberData(nameof(RevisionSequencePermutations))]
    [Theory]
    public async Task TestCreatePost_ThenPerformMixedOperationsToGetPolymorphicRevisionHistory(
        IList<RevisionType> revisionSequence)
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();

        // the first revision in the sequence is the create-post one
        RevisionType[] seq = [default, ..revisionSequence];

        var baseContext = new RevisionMakerContextForApitest<Routing>(_logger, dbContext, rLogger, _cache);

        await PolymorphicRevisionHistoryWorker(baseContext, CreateNextUser, MakePostRevision, seq,
            FetchPostRevisionMetadata, null);
        return;

        async Task<(string, IRevisionMakerUserSession)> CreateNextUser(IRevisionMakerContext ctx)
        {
            var context = (RevisionMakerContextForApitest<Routing>)ctx;
            var (email, user) = await _nextUserAsync(context.DbContext);
            var userSession = new RevisionMakerApitestUserContext
            {
                User = user,
                CTokenRef = RefBox.Create(new SharedContent.ConcurrencyToken())
            } as IRevisionMakerUserSession;
            return (email, userSession);
        }

        async Task<IRevision> MakePostRevision(RevisionMakerSession sess, RevisionType revT, int revIdx)
        {
            var (logger, dbContext, rLogger, cache) = (RevisionMakerContextForApitest<Routing>)sess.Context;
            var (user, cTokenRef) = (RevisionMakerApitestUserContext)sess.UserSession;
            var uid = user.RequireUid();
            var userEmail = sess.UserEmail;
            var slugRef = sess.SlugRef;

            if (revIdx == 0)
            {
                logger.LogInformation("Create post");
                var post = new Contents($"Hello {_nextPostId}", "# World");
                var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
                    TestContext.Current.CancellationToken);
                slugRef.Value = insertResult.RequireSuccess(logger, "create-post");
                return new Revision
                {
                    AuthorHandle = userEmail,
                    Number = 1
                };
            }

            var slug = slugRef.AssertedValue(string.IsNullOrEmpty, invert: true);
            switch (revT)
            {
                case RevisionType.Content:
                    var post = new Contents($"Hello {_nextPostId}", $"# {_nextPostId}");
                    var updateResult = await PostRouting.DoSubmitBlogEntryEditForNameAsync(slug, uid, post, default,
                        cTokenRef.Value, dbContext, TestContext.Current.CancellationToken);
                    updateResult.RequireSuccess(logger, $"update-post r{revIdx}");
                    return new Revision { AuthorHandle = userEmail, Number = revIdx + 1 };
                case RevisionType.Tag:
                    var tags = new PostTags { Tags = [$"r{revIdx}"] };
                    var tagsResult = await PostRouting.DoSubmitChangeTagsForNameAsync(slug, uid, new SetTags(tags),
                        cTokenRef.Value,
                        dbContext, TestContext.Current.CancellationToken);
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

        async Task<IEnumerable<IRevision>> FetchPostRevisionMetadata(RevisionMakerSession sess)
        {
            var slug = sess.SlugRef.Value;
            var (_, dbContext, _, cache) = (RevisionMakerContextForApitest<Routing>)sess.Context;
            var userSession = (RevisionMakerApitestUserContext)sess.UserSession;
            var cToken = userSession.CTokenRef.Value;

            var page = await PostRouting.DoGetManagePageForNameAndPermissionAsync(slug, default, cToken,
                dbContext, TestContext.Current.CancellationToken);
            return page.Match(revisions => revisions.Revisions, f => throw new FailureException(f));
        }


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

    private async Task<(string Slug, ClaimsPrincipal User, int StaleToken)> _createPostWithStaleAccessCacheAsync(
        AppDbContext dbContext)
    {
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-post");

        // Prime access-post/{slug} with the current pver, then advance pver behind the server's back. This is
        // the state left behind by a racing update: permissions are stale while content caches are empty.
        var filter = new ContentAccessPermissionFilter(
            _loggerFactory.CreateLogger<ContentAccessPermissionFilter>(), _cache, dbContext);
        var primed = await filter.GetPermissionsAsync(FilterConfigurationExtensions.ContentAccessFilterConfig,
            slug, user, TestContext.Current.CancellationToken);
        var staleToken = primed.Match(p => p.Item3.Value,
            () => throw new InvalidOperationException("expected permissions"));

        _logger.LogInformation("Advance pver out-of-band");
        await dbContext.Posts
            .Where(p => p.Slug == slug)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.PVer, p => p.PVer + 1),
                TestContext.Current.CancellationToken);
        dbContext.ChangeTracker.Clear();
        var freshToken = await dbContext.Posts
            .Where(p => p.Slug == slug)
            .Select(p => p.PVer)
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(staleToken + 1, freshToken);
        return (slug, user, staleToken);
    }

    [Fact]
    public async Task TestFetchAfterOutOfBandUpdate_ThroughAccessFilter_RecoversAndDoesNotCacheConflict()
    {
        await using var dbContext = _contextFactory();
        var (slug, user, staleToken) = await _createPostWithStaleAccessCacheAsync(dbContext);
        var config = FilterConfigurationExtensions.ContentAccessFilterConfig;
        var filter = new ContentAccessPermissionFilter(
            _loggerFactory.CreateLogger<ContentAccessPermissionFilter>(), _cache, dbContext);
        var context = _makeFilterContext(HttpMethods.Get, slug, user);
        await config.InvokeAsync(context, _ => ValueTask.FromResult<object?>(null));

        var seenTokens = new List<int>();
        var handlerCalls = 0;
        async ValueTask<object?> Next(EndpointFilterInvocationContext c)
        {
            handlerCalls++;
            var cToken = c.HttpContext.RequireConcurrencyToken();
            seenTokens.Add(cToken.Value);
            var entry = await PostRouting.DoGetRenderedBlogEntryForNameAsync(slug, cToken, dbContext,
                TestContext.Current.CancellationToken);
            return entry.Match<IResult>(contents => TypedResults.Ok(contents), FailureExtensions.AsResult);
        }

        var result = await filter.InvokeAsync(context, Next);

        Assert.Multiple(
            () => Assert.Equal(2, handlerCalls), // stale TestContext.Current.CancellationToken then retry
            () => Assert.Equal([staleToken, staleToken + 1], seenTokens),
            () => Assert.IsType<Ok<PostContents>>(result)
        );
        // the retry only succeeds if the conflict was not written to md/ or html.body/
        var cached = await _cache.TryGetAsync<RepositorySupport.PostPermissions?>(
            $"access-post/{slug}", token: TestContext.Current.CancellationToken);
        Assert.True(cached.HasValue);
        Assert.Equal(staleToken + 1, cached.Value!.ConcurrencyToken.Value);
    }

    [Fact]
    public async Task TestFetchRevisionsAfterOutOfBandUpdate_ThroughAccessFilter_RecoversAndDoesNotCacheConflict()
    {
        await using var dbContext = _contextFactory();
        var (slug, user, staleToken) = await _createPostWithStaleAccessCacheAsync(dbContext);
        var config = FilterConfigurationExtensions.ContentAccessFilterConfig;
        var filter = new ContentAccessPermissionFilter(
            _loggerFactory.CreateLogger<ContentAccessPermissionFilter>(), _cache, dbContext);
        var context = _makeFilterContext(HttpMethods.Get, slug, user);
        await config.InvokeAsync(context, _ => ValueTask.FromResult<object?>(null));

        var seenTokens = new List<int>();
        var handlerCalls = 0;
        async ValueTask<object?> Next(EndpointFilterInvocationContext c)
        {
            handlerCalls++;
            var cToken = c.HttpContext.RequireConcurrencyToken();
            seenTokens.Add(cToken.Value);
            var revisions = await PostRouting.DoGetRevisionsForContentAsync(slug, cToken, dbContext,
                TestContext.Current.CancellationToken);
            return revisions.Match<IResult>(r => TypedResults.Ok(r), FailureExtensions.AsResult);
        }

        var result = await filter.InvokeAsync(context, Next);

        Assert.Multiple(
            () => Assert.Equal(2, handlerCalls),
            () => Assert.Equal([staleToken, staleToken + 1], seenTokens),
            () => Assert.IsType<Ok<IEnumerable<IRevision>>>(result)
        );
    }

    [Fact]
    public async Task TestManageAfterOutOfBandDelete_ThroughStaleAccessCache_ReturnsNotFound()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var result = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var slug = result.RequireSuccess(_logger, "create-post");

        var config = FilterConfigurationExtensions.ContentAccessFilterConfig;
        var filter = new ContentAccessPermissionFilter(
            _loggerFactory.CreateLogger<ContentAccessPermissionFilter>(), _cache, dbContext);

        _logger.LogInformation("Prime access cache");
        var primed = await filter.GetPermissionsAsync(config, slug, user, TestContext.Current.CancellationToken);
        Assert.True(primed.IsSome);

        // Delete without going through DoDeleteBlogEntryAsync: that would invalidate access-post/{slug}, which is
        // exactly the stale state a concurrent delete leaves for a request that already passed the filter.
        _logger.LogInformation("Delete post out-of-band without invalidating the access cache");
        dbContext.ChangeTracker.Clear();
        await dbContext.Posts.Where(p => p.Slug == slug).ExecuteDeleteAsync(TestContext.Current.CancellationToken);

        var context = _makeFilterContext(HttpMethods.Get, slug, user);
        await config.InvokeAsync(context, _ => ValueTask.FromResult<object?>(null));
        var handlerCalls = 0;
        async ValueTask<object?> Next(EndpointFilterInvocationContext c)
        {
            handlerCalls++;
            var cToken = c.HttpContext.RequireConcurrencyToken();
            var stats = await PostRouting.DoGetManagePageForNameAndPermissionAsync(slug, new PostTags(), cToken,
                dbContext, TestContext.Current.CancellationToken);
            return stats.Match<IResult>(s => TypedResults.Ok(s), FailureExtensions.AsResult);
        }

        var filterResult = await filter.InvokeAsync(context, Next);

        Assert.Multiple(
            () => Assert.Equal(1, handlerCalls),
            () => Assert.IsType<NotFound>(filterResult)
        );
    }

    #endregion
}
