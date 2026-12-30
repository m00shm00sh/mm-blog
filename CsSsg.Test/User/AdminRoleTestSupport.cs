using System.Diagnostics.CodeAnalysis;

using CsSsg.Src.Db;
using CsSsg.Src.User;

namespace CsSsg.Test.User;
using Role = (RoleNamespace, string);

[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class AdminRoleTestSupport
{
    // Re-export the production role tags so HTML/JSON API test projects can use them via internals access.
    internal const string TAG_ADMIN_CONTENT = RepositoryConstants.TAG_ADMIN_CONTENT;
    internal const string TAG_ADMIN_USERS = RepositoryConstants.TAG_ADMIN_USERS;

    internal static async Task GrantRoleAsync(AppDbContext db, string email, Role role, CancellationToken token)
    {
        var uid = (await db.FindUserByEmailAsync(email, token))
            .Match(id => id, _ => throw new InvalidOperationException("user not found"));
        var entry = (await db.FindEntryForUserAsync(uid, token))
            .Match(e => e, () => throw new InvalidOperationException("user not found"));
        var result = await db.SetUserRolesAsync(uid, [.. entry.Roles, role], uid, token);
        Assert.True(result.IsNone, $"failed to grant {role}: {result}");
    }

    internal static async Task<List<Role>> GetRolesAsync(AppDbContext db, string email, CancellationToken token)
        => (await db.FindEntryForUserByEmailAsync(email, token))
            .Match(e => e.Roles, () => throw new InvalidOperationException("user not found"));
}
