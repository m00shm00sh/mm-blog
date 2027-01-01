namespace CsSsg.Src.Slices.ViewModels.User;

/// <summary>
/// A user shown in the HTML API admin user list.
/// </summary>
/// <param name="Email">user email</param>
/// <param name="CreatedAt">user creation timestamp</param>
/// <param name="UpdatedAt">user last update timestamp</param>
/// <param name="Usage">storage usage of content owned by the user</param>
/// <param name="Roles">highlighted role tokens with filter links</param>
/// <param name="DetailsLink">link to the existing user details page</param>
/// <param name="RolesLink">link to the existing current-roles page</param>
/// <param name="RoleHistoryLink">link to the existing role-history page</param>
public sealed record AdminUserEntry(
    string Email,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    CsSsg.Src.User.UserUsage Usage,
    IReadOnlyList<RoleTokenView> Roles,
    string DetailsLink,
    string RolesLink,
    string RoleHistoryLink);

/// <summary>
/// An active role filter shown as a removable chip on the admin user list.
/// </summary>
/// <param name="Token">formatted namespace:tag token</param>
/// <param name="Namespace">formatted namespace name for highlighting</param>
/// <param name="RemoveLink">link that removes this filter while preserving the others</param>
public sealed record AdminRoleFilter(string Token, string Namespace, string RemoveLink);

/// <summary>
/// The admin user list page.
/// </summary>
/// <param name="Users">users on the current page</param>
/// <param name="ActiveRoleFilters">role filters currently applied</param>
/// <param name="RoleFilterValue">value pre-filled in the role filter input</param>
/// <param name="AdminUsersEndpoint">form destination for the role filter</param>
/// <param name="NextPageLink">link to the next page, if one exists</param>
/// <param name="ClearFiltersLink">link to the unfiltered first page</param>
/// <param name="HomeLink">link back to the user home page</param>
public sealed record AdminUsersPage(
    IReadOnlyList<AdminUserEntry> Users,
    IReadOnlyList<AdminRoleFilter> ActiveRoleFilters,
    string RoleFilterValue,
    string AdminUsersEndpoint,
    string? NextPageLink,
    string ClearFiltersLink,
    string HomeLink);
