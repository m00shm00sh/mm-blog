using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.User;
using Role = (RoleNamespace, string);

/// <summary>
/// Supporting types and helpers for the user repository extensions.
/// </summary>
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static class RepositorySupport
{
    internal record UserClaims(Guid Id, List<Role> Roles, int PVer = 1);

    internal static readonly IReadOnlyList<Role> DefaultRoles =
    [
        (RoleNamespace.View, Post.RepositoryConstants.TAG_PUBLIC),
        (RoleNamespace.View, Post.RepositoryConstants.TAG_UNLISTED),
        (RoleNamespace.Search, Post.RepositoryConstants.TAG_PUBLIC),
        (RoleNamespace.EditComment, Post.RepositoryConstants.TAG_PUBLIC),
        (RoleNamespace.Special, RepositoryConstants.TAG_SPECIAL_CREATE_POST),
        (RoleNamespace.Special, RepositoryConstants.TAG_SPECIAL_CREATE_MEDIA),
    ];

    extension(ClaimsPrincipal user)
    {
        /// <summary>
        /// Checks whether the user may act as the owner of any post or medium.
        /// </summary>
        public bool HasAdminContentPermission()
            => user.GetRoles(RoleNamespace.Special).Contains(RepositoryConstants.TAG_ADMIN_CONTENT);

        /// <summary>
        /// Checks whether the user may change roles of or delete other users.
        /// </summary>
        public bool HasAdminUsersPermission()
            => user.GetRoles(RoleNamespace.Special).Contains(RepositoryConstants.TAG_ADMIN_USERS);
    }

    internal static bool IsAdminRole(Role role)
        => role.Item1 == RoleNamespace.Special
           && role.Item2 is RepositoryConstants.TAG_ADMIN_CONTENT or RepositoryConstants.TAG_ADMIN_USERS;

    internal static bool HasSpecialRole(ClaimsPrincipal user, string tag)
        => user.GetRoles(RoleNamespace.Special).Contains(tag);

    internal static int GetSpecialRoleValue(ClaimsPrincipal user, string prefix)
    {
        var value = user.GetRoles(RoleNamespace.Special)
            .FirstOrDefault(role => role.StartsWith(prefix))?[prefix.Length..];
        return value != null ? int.Parse(value, CultureInfo.InvariantCulture) : 50 * (1024 * 1024);
    }

    internal static UserEntry _toUserEntry(Src.Db.User user)
        => new()
        {
            Id = user.Id,
            Email = user.Email,
            Roles = user.Tags.Select(Role (r) => (r.Namespace, r.Tag)).ToList(),
            CreatedAt = user.CreatedAt,
            UpdatedAt = user.UpdatedAt
        };

    extension(Request req)
    {
        internal async Task<Src.Db.User> ToDbRow(IPasswordHasher passwordSvc)
            => new()
            {
                Email = req.Email,
                PassV2 = await passwordSvc.CreateHashString(req.Password)
            };
    }

    extension(Src.Db.User user)
    {
        internal Failure? CheckValidity()
        {
            if (user.Email.Length is < 1 or > RepositoryConstants.USER_EMAIL_MAXLEN)
                return Failure.TooLong;
            if (user.PassV2.Length > RepositoryConstants.USER_PASSV2_MAXLEN)
                throw new InvalidOperationException("Unexpected password hash length.");
            return null;
        }
    }
}
