using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.Media;
using CsSsg.Src.Storage;
using CsSsg.Src.Post;
using static CsSsg.Src.Post.IManageCommand;
using static CsSsg.Src.Post.RoutingExtensions;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;
using static CsSsg.Src.User.RoutingExtensions;
using CsSsg.Test.Post;
using CsSsg.Test.StreamSupport;

using PostRouting = CsSsg.Src.Post.Routing;
using MediaRouteLogger = CsSsg.Src.Media.Routing;
using MediaRoutingBuilder = CsSsg.Test.Media.MediaRouting;
using MObject = CsSsg.Src.SharedTypes.ContentBlob;

namespace CsSsg.Test.User;

public partial class ApiTests
{
    [Fact]
    public void TestRoleCommand_ParsesStrictNamespaceTokensAndNormalizesTags()
    {
        var parsed = ReplaceUserRoles.FromAssignments([
            new RoleAssignment("view", "T"),
            new RoleAssignment("edit-comment", "X")
        ]);
        var roles = parsed.Match(command => command.Roles,
            error => throw new InvalidOperationException(error.Message));
        Assert.Contains((RoleNamespace.View, "t"), roles);
        Assert.Contains((RoleNamespace.EditComment, "x"), roles);

        Assert.True(ReplaceUserRoles.FromAssignments([new RoleAssignment("read", "public")]).IsLeft);
        Assert.True(ReplaceUserRoles.FromAssignments([new RoleAssignment("write", "public")]).IsLeft);
    }

    [Fact]
    public void TestRoleFilterParser_NormalizesDeduplicatesAndRejectsInvalidTokens()
    {
        var parsed = RoleTokens.ParseFilter([
            "View:Public  edit:Editors",
            "view:public",
            "edit-comment:Foo"
        ]);
        var roles = parsed.Match(r => r, error => throw new InvalidOperationException(error));
        Assert.Equal(3, roles.Count);
        Assert.Contains((RoleNamespace.View, "public"), roles);
        Assert.Contains((RoleNamespace.Edit, "editors"), roles);
        Assert.Contains((RoleNamespace.EditComment, "foo"), roles);

        Assert.True(RoleTokens.ParseFilter(["view:"]).IsLeft);
        Assert.True(RoleTokens.ParseFilter(["bad:tag"]).IsLeft);
        var tooMany = RoleTokens.ParseFilter([
            string.Join(' ', Enumerable.Range(0, RoleTokens.MaxFilterRoles + 1).Select(i => $"view:r{i}"))
        ]);
        Assert.True(tooMany.IsLeft);
        Assert.Empty(RoleTokens.ParseFilter(Array.Empty<string>()).Match(r => r,
            _ => throw new InvalidOperationException("expected empty role filter")));
    }

    [Fact]
    public async Task TestAdminUsers_RoleTagGrantsAndRevokesPostAccess()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<PostRouting>();
        var (_, ownerClaims) = await _signupUserAsync(dbContext);
        var (readerRequest, readerClaims) = await _signupUserAsync(dbContext);
        var (_, adminClaims) = await _signupUserAsync(dbContext);
        var owner = ownerClaims.ToIdentity();
        var reader = readerClaims.ToIdentity();
        var readerUid = readerClaims.Id;

        _logger.LogInformation("Create a tagged post as the owner");
        var post = new Contents($"Hello-{Guid.NewGuid():N}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post,
            ownerClaims.Id, dbContext, TestContext.Current.CancellationToken);
        var slug = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();
        (await PostRouting.DoSubmitChangeTagsForNameAsync(slug, ownerClaims.Id,
                new SetTags(new PostTags(PostVisibility.Tags, ["T"])), cToken, dbContext,
                TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "chtag");

        var filter = new ContentAccessPermissionFilter(
            _loggerFactory.CreateLogger<ContentAccessPermissionFilter>(), _cache, dbContext);
        var config = CsSsg.Src.Post.FilterConfigurationExtensions.ContentAccessFilterConfig;

        _logger.LogInformation("Reader without the role tag cannot access the post");
        var denied = await filter.GetPermissionsAsync(config, slug, reader, TestContext.Current.CancellationToken);
        denied.Match(p => Assert.Equal(AccessLevel.None, p.Item1),
            () => Assert.Fail("expected permissions but got none"));

        var admin = await dbContext.GrantRolesAndRefreshClaimsAsync(adminClaims.ToIdentity(),
            TestContext.Current.CancellationToken,
            (RoleNamespace.Special, CsSsg.Src.User.RepositoryConstants.TAG_ADMIN_USERS));
        var grantResult = await DoReplaceUserRolesAsync(admin, readerRequest.Email, [(RoleNamespace.View, "t")],
            dbContext, TestContext.Current.CancellationToken);
        Assert.True(grantResult.IsNone, $"role grant failed: {grantResult}");

        _logger.LogInformation("Reader with view:t can access the post");
        reader = await dbContext.RefreshClaimsAsync(readerUid, TestContext.Current.CancellationToken);
        var allowed = await filter.GetPermissionsAsync(config, slug, reader, TestContext.Current.CancellationToken);
        allowed.Match(p => Assert.Equal(AccessLevel.Read, p.Item1),
            () => Assert.Fail("expected permissions but got none"));

        _logger.LogInformation("Removing view:t revokes access");
        var revokeResult = await DoReplaceUserRolesAsync(admin, readerRequest.Email, [], dbContext,
            TestContext.Current.CancellationToken);
        Assert.True(revokeResult.IsNone, $"role revoke failed: {revokeResult}");
        reader = await dbContext.RefreshClaimsAsync(readerUid, TestContext.Current.CancellationToken);
        var deniedAgain = await filter.GetPermissionsAsync(config, slug, reader,
            TestContext.Current.CancellationToken);
        deniedAgain.Match(p => Assert.Equal(AccessLevel.None, p.Item1),
            () => Assert.Fail("expected permissions but got none"));
    }

    [Fact]
    public async Task TestAdminUsers_RoleTagGrantsAndRevokesMediaAccess()
    {
        await using var dbContext = _contextFactory();
        var mediaRouting = new MediaRoutingBuilder(_loggerFactory, _cache).Shared;
        var rLogger = _loggerFactory.CreateLogger<MediaRouteLogger>();
        var (_, ownerClaims) = await _signupUserAsync(dbContext);
        var (readerRequest, readerClaims) = await _signupUserAsync(dbContext);
        var (_, adminClaims) = await _signupUserAsync(dbContext);
        var owner = ownerClaims.ToIdentity();
        var reader = readerClaims.ToIdentity();
        var readerUid = readerClaims.Id;

        _logger.LogInformation("Create a tagged medium as the owner");
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new MObject("xxx/aaa", ":inline:", stream.DeclaredLength);
        var name = $"smiley{Guid.NewGuid():N}.png";
        var createResult = await mediaRouting.DoSubmitMediaCreationAsync(name, file, stream, owner,
            new StorageConnections(dbContext), TestContext.Current.CancellationToken);
        var slug = createResult.RequireSuccess(_logger, "create-media");
        var cToken = new SharedContent.ConcurrencyToken();
        (await mediaRouting.DoSubmitChangeTagsForNameAsync(slug, ownerClaims.Id,
                new SetTags(new PostTags(PostVisibility.Tags, ["T"])), cToken, dbContext,
                TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "chtag");

        var filter = new ContentAccessPermissionFilter(
            _loggerFactory.CreateLogger<ContentAccessPermissionFilter>(), _cache, dbContext);
        var config = CsSsg.Src.Media.FilterConfigurationExtensions.ContentAccessFilterConfig;

        _logger.LogInformation("Reader without the role tag cannot access the medium");
        var denied = await filter.GetPermissionsAsync(config, slug, reader, TestContext.Current.CancellationToken);
        denied.Match(p => Assert.Equal(AccessLevel.None, p.Item1),
            () => Assert.Fail("expected permissions but got none"));

        var admin = await dbContext.GrantRolesAndRefreshClaimsAsync(adminClaims.ToIdentity(),
            TestContext.Current.CancellationToken,
            (RoleNamespace.Special, CsSsg.Src.User.RepositoryConstants.TAG_ADMIN_USERS));
        var grantResult = await DoReplaceUserRolesAsync(admin, readerRequest.Email, [(RoleNamespace.View, "t")],
            dbContext, TestContext.Current.CancellationToken);
        Assert.True(grantResult.IsNone, $"role grant failed: {grantResult}");

        _logger.LogInformation("Reader with view:t can access the medium");
        reader = await dbContext.RefreshClaimsAsync(readerUid, TestContext.Current.CancellationToken);
        var allowed = await filter.GetPermissionsAsync(config, slug, reader, TestContext.Current.CancellationToken);
        allowed.Match(p => Assert.Equal(AccessLevel.Read, p.Item1),
            () => Assert.Fail("expected permissions but got none"));

        _logger.LogInformation("Removing view:t revokes access");
        var revokeResult = await DoReplaceUserRolesAsync(admin, readerRequest.Email, [], dbContext,
            TestContext.Current.CancellationToken);
        Assert.True(revokeResult.IsNone, $"role revoke failed: {revokeResult}");
        reader = await dbContext.RefreshClaimsAsync(readerUid, TestContext.Current.CancellationToken);
        var deniedAgain = await filter.GetPermissionsAsync(config, slug, reader,
            TestContext.Current.CancellationToken);
        deniedAgain.Match(p => Assert.Equal(AccessLevel.None, p.Item1),
            () => Assert.Fail("expected permissions but got none"));
    }

    [Fact]
    public async Task TestAdminUsers_RoleHistoryRecordsInitialAndAdminRevisions()
    {
        await using var dbContext = _contextFactory();
        var (_, adminClaims) = await _signupUserAsync(dbContext);
        var (targetRequest, targetClaims) = await _signupUserAsync(dbContext);

        var initial = await dbContext.UserRoleHistories.AsNoTracking()
            .Where(h => h.UserId == targetClaims.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(1, initial.RevisionNumber),
            () => Assert.Null(initial.AuthorId));

        var admin = await dbContext.GrantRolesAndRefreshClaimsAsync(adminClaims.ToIdentity(),
            TestContext.Current.CancellationToken,
            (RoleNamespace.Special, CsSsg.Src.User.RepositoryConstants.TAG_ADMIN_USERS));
        var updateResult = await DoReplaceUserRolesAsync(admin, targetRequest.Email,
            [(RoleNamespace.View, "history")], dbContext, TestContext.Current.CancellationToken);
        Assert.True(updateResult.IsNone, $"role update failed: {updateResult}");

        var history = await dbContext.UserRoleHistories.AsNoTracking()
            .Where(h => h.UserId == targetClaims.Id)
            .OrderByDescending(h => h.RevisionNumber)
            .Select(h => new
            {
                h.AuthorId,
                h.RevisionNumber,
                Items = h.Items.Select(i => new { i.Namespace, i.Tag }).ToList()
            })
            .FirstAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(2, history.RevisionNumber),
            () => Assert.Equal(adminClaims.Id, history.AuthorId),
            () => Assert.Contains((RoleNamespace.View, "history"),
                history.Items.Select(i => (i.Namespace, i.Tag))));
    }

    [Fact]
    public async Task TestGetRoleHistoryForUser_ReturnsInitialAndAdminRevisions()
    {
        await using var dbContext = _contextFactory();
        var (adminRequest, adminClaims) = await _signupUserAsync(dbContext);
        var (targetRequest, targetClaims) = await _signupUserAsync(dbContext);

        var initial = (await dbContext.GetRoleHistoryForUserAsync(targetClaims.Id,
                TestContext.Current.CancellationToken))
            .Match(r => r, f => throw new InvalidOperationException($"history fetch failed: {f}"));
        var initialRevision = Assert.Single(initial);
        Assert.Multiple(
            () => Assert.Equal(1, initialRevision.Number),
            () => Assert.Null(initialRevision.AuthorHandle),
            () => Assert.Contains("view:public", initialRevision.Added));

        var admin = await dbContext.GrantRolesAndRefreshClaimsAsync(adminClaims.ToIdentity(),
            TestContext.Current.CancellationToken,
            (RoleNamespace.Special, CsSsg.Src.User.RepositoryConstants.TAG_ADMIN_USERS));
        var updateResult = await DoReplaceUserRolesAsync(admin, targetRequest.Email,
            [(RoleNamespace.View, "history")], dbContext, TestContext.Current.CancellationToken);
        Assert.True(updateResult.IsNone, $"role update failed: {updateResult}");

        var history = (await dbContext.GetRoleHistoryForUserAsync(targetClaims.Id,
                TestContext.Current.CancellationToken))
            .Match(r => r, f => throw new InvalidOperationException($"history fetch failed: {f}"));
        var latest = history.First();
        Assert.Multiple(
            () => Assert.Equal(2, history.Count),
            () => Assert.Equal(2, latest.Number),
            () => Assert.Equal(adminRequest.Email, latest.AuthorHandle),
            () => Assert.Contains("view:history", latest.Added));
    }

    [Fact]
    public async Task TestGetRoleHistoryForUser_ReturnsNotFoundForMissingUser()
    {
        await using var dbContext = _contextFactory();
        var result = await dbContext.GetRoleHistoryForUserAsync(Guid.NewGuid(),
            TestContext.Current.CancellationToken);
        Assert.Equal(Failure.NotFound, result.Match(_ => default, f => f));
    }

    [Fact]
    public async Task TestDoGetUserRoles_AllowsAnyAuthenticatedUser()
    {
        await using var dbContext = _contextFactory();
        var (_, userClaims) = await _signupUserAsync(dbContext);
        var (targetRequest, _) = await _signupUserAsync(dbContext);

        var result = await DoGetUserRolesAsync(userClaims.ToIdentity(), targetRequest.Email, dbContext,
            TestContext.Current.CancellationToken);
        var ok = result.Result as Ok<IReadOnlyCollection<RoleAssignment>>;
        Assert.NotNull(ok);
        Assert.Contains(new RoleAssignment("view", "public"), ok.Value);
    }

    [Fact]
    public async Task TestDoGetUserRoleHistory_AllowsSelfAndAdminButForbidsOtherUsers()
    {
        await using var dbContext = _contextFactory();
        var (userRequest, userClaims) = await _signupUserAsync(dbContext);
        var (targetRequest, _) = await _signupUserAsync(dbContext);
        var (_, adminClaims) = await _signupUserAsync(dbContext);
        var admin = await dbContext.GrantRolesAndRefreshClaimsAsync(adminClaims.ToIdentity(),
            TestContext.Current.CancellationToken,
            (RoleNamespace.Special, CsSsg.Src.User.RepositoryConstants.TAG_ADMIN_USERS));

        var selfResult = await DoGetUserRoleHistoryAsync(userClaims.ToIdentity(), null, dbContext,
            TestContext.Current.CancellationToken);
        Assert.IsType<Ok<IReadOnlyCollection<TagRevision>>>(selfResult);

        var ownResult = await DoGetUserRoleHistoryAsync(userClaims.ToIdentity(), userRequest.Email, dbContext,
            TestContext.Current.CancellationToken);
        Assert.IsType<Ok<IReadOnlyCollection<TagRevision>>>(ownResult);

        var forbiddenResult = await DoGetUserRoleHistoryAsync(userClaims.ToIdentity(), targetRequest.Email,
            dbContext, TestContext.Current.CancellationToken);
        Assert.IsType<ForbidHttpResult>(forbiddenResult);

        var adminResult = await DoGetUserRoleHistoryAsync(admin, targetRequest.Email, dbContext,
            TestContext.Current.CancellationToken);
        Assert.IsType<Ok<IReadOnlyCollection<TagRevision>>>(adminResult);
    }
}
