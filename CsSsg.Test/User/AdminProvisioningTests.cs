using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;
using PostRepositoryConstants = CsSsg.Src.Post.RepositoryConstants;

using CsSsg.Test.Fixtures;
using CsSsg.Test.Post;
using CsSsg.Test.SharedTypes;

namespace CsSsg.Test.User;

public class AdminProvisioningTests(PostgresFixture fixture, PasswordHashingFixture hashingFixture)
    : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>
{
    private readonly Func<AppDbContext> _contextFactory = fixture.CreateContext;

    [Fact]
    public async Task TestCreateUser_DefaultRolesAndOptOut()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var defaultDetails = TestUserFactory.NextDetails("provision-default");
        var noDefaultDetails = TestUserFactory.NextDetails("provision-nodefault");

        var defaultResult = await AdminProvisioning.CreateUserAsync(db, hashingFixture.Hasher,
            defaultDetails.Email, defaultDetails.Password, includeDefaultRoles: true, includeAdminRoles: false,
            [], token);
        var noDefaultResult = await AdminProvisioning.CreateUserAsync(db, hashingFixture.Hasher,
            noDefaultDetails.Email, noDefaultDetails.Password, includeDefaultRoles: false,
            includeAdminRoles: false, [(RoleNamespace.Edit, "custom")], token);
        var defaultId = defaultResult.RequireSuccess(NullLogger.Instance, "create-default");
        var noDefaultId = noDefaultResult.RequireSuccess(NullLogger.Instance, "create-nodefault");

        Assert.NotEqual(Guid.Empty, defaultId);
        Assert.NotEqual(Guid.Empty, noDefaultId);
        var defaultRoles = await AdminRoleTestSupport.GetRolesAsync(db, defaultDetails.Email, token);
        var noDefaultRoles = await AdminRoleTestSupport.GetRolesAsync(db, noDefaultDetails.Email, token);
        Assert.Contains((RoleNamespace.View, PostRepositoryConstants.TAG_PUBLIC), defaultRoles);
        Assert.DoesNotContain((RoleNamespace.Special, RepositoryConstants.TAG_ADMIN_CONTENT), defaultRoles);
        Assert.Equal([(RoleNamespace.Edit, "custom")], noDefaultRoles);

        var login = await db.LoginUserAsync(defaultDetails, hashingFixture.Hasher, token);
        Assert.True(login.IsRight);
        await AssertProvisioningHistoryAsync(db, defaultId, token);
        await AssertProvisioningHistoryAsync(db, noDefaultId, token);
    }

    [Fact]
    public async Task TestCreateUser_AdminAndExtraRoles()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var details = TestUserFactory.NextDetails("provision-admin");

        var result = await AdminProvisioning.CreateUserAsync(db, hashingFixture.Hasher, details.Email,
            details.Password, includeDefaultRoles: false, includeAdminRoles: true,
            [(RoleNamespace.Edit, "team"), (RoleNamespace.Special, RepositoryConstants.TAG_ADMIN_CONTENT)], token);

        var id = result.RequireSuccess(NullLogger.Instance, "create-admin-extra");
        var roles = await AdminRoleTestSupport.GetRolesAsync(db, details.Email, token);
        Assert.Contains((RoleNamespace.Special, RepositoryConstants.TAG_ADMIN_CONTENT), roles);
        Assert.Contains((RoleNamespace.Special, RepositoryConstants.TAG_ADMIN_USERS), roles);
        Assert.Contains((RoleNamespace.Edit, "team"), roles);
        Assert.DoesNotContain((RoleNamespace.View, PostRepositoryConstants.TAG_PUBLIC), roles);
        await AssertProvisioningHistoryAsync(db, id, token);
    }

    [Fact]
    public async Task TestCreateUser_RejectsInvalidInputAndDuplicateEmail()
    {
        await using var db = _contextFactory();
        var hasher = hashingFixture.Hasher;
        var token = TestContext.Current.CancellationToken;
        var details = TestUserFactory.NextDetails("provision-duplicate");

        var badEmail = await AdminProvisioning.CreateUserAsync(db, hasher, "invalid/email", "password",
            true, false, [], token);
        var badPassword = await AdminProvisioning.CreateUserAsync(db, hasher, details.Email, "", true,
            false, [], token);
        var first = await AdminProvisioning.CreateUserAsync(db, hasher, details.Email, details.Password,
            true, false, [], token);
        var duplicate = await AdminProvisioning.CreateUserAsync(db, hasher, details.Email, "second", true,
            false, [], token);

        badEmail.RequireFailure(NullLogger.Instance, "bad-email", Failure.BadRequest);
        badPassword.RequireFailure(NullLogger.Instance, "bad-password", Failure.BadRequest);
        first.RequireSuccess(NullLogger.Instance, "create-first");
        duplicate.RequireFailure(NullLogger.Instance, "create-duplicate", Failure.Conflict);
    }

    [Fact]
    public async Task TestCreateUser_Argon2HashWorksWithProductionLogin()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var details = TestUserFactory.NextDetails("provision-argon2");
        var hasher = new Argon2IdPasswordHasher();

        var result = await AdminProvisioning.CreateUserAsync(db, hasher, details.Email, details.Password,
            true, false, [], token);
        result.RequireSuccess(NullLogger.Instance, "create-argon2");

        var stored = await db.Users.AsNoTracking()
            .Where(u => u.Email == details.Email)
            .Select(u => u.PassV2)
            .SingleAsync(token);
        Assert.StartsWith("$argon2", stored, StringComparison.Ordinal);
        Assert.True((await db.LoginUserAsync(details, hasher, token)).IsRight);
        var wrongPassword = details with { Password = details.Password + "!" };
        Assert.True((await db.LoginUserAsync(wrongPassword, hasher, token)).IsLeft);
    }

    private static async Task AssertProvisioningHistoryAsync(AppDbContext db, Guid userId, CancellationToken token)
    {
        var history = (await db.GetRoleHistoryForUserAsync(userId, token))
            .Match(r => r, failure => throw new InvalidOperationException($"history fetch failed: {failure}"));
        Assert.NotEmpty(history);
        Assert.All(history, revision =>
            Assert.Equal(AdminProvisioning.ProvisioningActorEmail, revision.AuthorHandle));
    }
}
