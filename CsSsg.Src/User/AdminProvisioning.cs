using LanguageExt;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.User;

using static RepositoryConstants;
using Role = (RoleNamespace, string);

internal static class AdminProvisioning
{
    // Fixed UUIDv5 derived from "https://csssg.invalid/actors/cli-provisioning".
    // Migration 0028_AddProvisioningActor.sql seeds the matching users row so role history can reference it.
    internal static readonly Guid ProvisioningActorId =
        Guid.Parse("2d29b6d9-6c38-5414-a355-e980fed7fcbe");

    internal const string ProvisioningActorEmail = "cli-provisioning@system.invalid";

    private static readonly Role[] AdminRoles =
    [
        (RoleNamespace.Special, TAG_ADMIN_CONTENT),
        (RoleNamespace.Special, TAG_ADMIN_USERS)
    ];

    internal static async Task<Either<Failure, Guid>> CreateUserAsync(AppDbContext db,
        IPasswordHasher passwordHasher, string email, string password, bool includeDefaultRoles,
        bool includeAdminRoles, IReadOnlyCollection<Role> extraRoles, CancellationToken token)
    {
        var request = new Request(email.Trim(), password);
        if (!request.IsValid())
            return Failure.BadRequest;

        var createResult = await db.CreateUserAsync(request, passwordHasher, token, includeDefaultRoles,
            ProvisioningActorId);
        if (createResult.Case is Failure createFailure)
            return createFailure;
        var claims = createResult.Match(value => value, _ => throw new InvalidOperationException());

        var desiredRoles = new List<Role>(claims.Roles);
        if (includeAdminRoles)
            desiredRoles.AddRange(AdminRoles);
        desiredRoles.AddRange(extraRoles);
        var normalizedRoles = desiredRoles
            .Select(RoleTokens.Normalize)
            .ToHashSet();
        if (normalizedRoles.SetEquals(claims.Roles.Select(RoleTokens.Normalize)))
            return claims.Id;

        var grantResult = await db.SetUserRolesAsync(claims.Id, [.. normalizedRoles],
            actorId: ProvisioningActorId, token);
        return grantResult.ToEither(claims.Id).Swap();
    }
}
