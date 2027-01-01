using LanguageExt;
using Microsoft.AspNetCore.Http;

using CsSsg.Src.Db;

namespace CsSsg.Src.User;
using Role = (RoleNamespace, string);

/// <summary>
/// User request.
/// </summary>
/// <param name="Email">user email</param>
/// <param name="Password">user password</param>
public readonly record struct Request(string Email, string Password)
{
    /// <summary>
    /// Checks request for validity.
    /// <br/>
    /// Known constraints:
    /// <list>
    ///     <item>Email cannot be empty or only whitespace</item>
    ///     <item>Email cannot contain '/'</item>
    ///     <item>Password cannot be empty or only whitespace</item>
    /// </list>
    /// </summary>
    public bool IsValid()
        => !string.IsNullOrWhiteSpace(Email) &&
           !Email.Contains('/') &&
           !string.IsNullOrWhiteSpace(Password);
}

/// <summary>
/// User details.
/// </summary>
/// <param name="Email">user email</param>
/// <param name="CreatedAt">timestamp of user create</param>
/// <param name="UpdatedAt">timestamp of user modify</param>
/// <param name="Roles">user's roles</param>
public readonly record struct UserEntry(Guid Id, string Email, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    List<Role> Roles);

/// <summary>
/// User details returned by the JSON API.
/// </summary>
/// <param name="Email">user email</param>
/// <param name="CreatedAt">timestamp of user create</param>
/// <param name="UpdatedAt">timestamp of user modify</param>
/// <param name="Roles">user's current roles</param>
/// <param name="Usage">storage usage of content currently owned by the user</param>
public readonly record struct UserDetails(string Email, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    IReadOnlyCollection<RoleAssignment> Roles, UserUsage Usage);

/// <summary>
/// Storage usage for the content currently owned by a user.
/// </summary>
/// <param name="ArticleCount">number of owned posts</param>
/// <param name="ArticleCharacterCount">sum of characters across owned post revisions</param>
/// <param name="ArticleStorageBytes">sum of UTF-8 bytes across owned post revisions</param>
/// <param name="MediaCount">number of owned media entries</param>
/// <param name="MediaStorageBytes">sum of bytes across owned media revisions</param>
public readonly record struct UserUsage(
    int ArticleCount,
    long ArticleCharacterCount,
    long ArticleStorageBytes,
    int MediaCount,
    long MediaStorageBytes);

/// <summary>
/// Maps <see cref="UserEntry"/> into the JSON-friendly <see cref="UserDetails"/> shape.
/// </summary>
internal static class UserEntryExtensions
{
    extension(UserEntry entry)
    {
        internal UserDetails ToDetails(UserUsage usage)
            => new(entry.Email, entry.CreatedAt, entry.UpdatedAt,
                entry.Roles.Select(RoleTokens.ToAssignment).ToList(), usage);
    }
}

/// <summary>
/// A role assignment accepted by the user role replacement API.
/// </summary>
/// <param name="Namespace">role namespace token (search, view, edit, special, edit-comment)</param>
/// <param name="Tag">role tag</param>
public readonly record struct RoleAssignment(string Namespace, string Tag);

/// <summary>
/// Complete role replacement command.
/// </summary>
/// <param name="Roles">roles to assign</param>
public readonly record struct ReplaceUserRoles(IReadOnlyCollection<Role> Roles)
{
    internal static Either<ArgumentException, ReplaceUserRoles> FromForm(IFormCollection form)
    {
        var rolesText = (string?)form["roles"] ?? string.Empty;
        return _parse(rolesText.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(token => RoleTokens.TryParseToken(token, out var role)
                ? Either<ArgumentException, Role>.Right(role)
                : new ArgumentException($"invalid role: {token}")));
    }

    internal static Either<ArgumentException, ReplaceUserRoles> FromAssignments(
        IEnumerable<RoleAssignment> assignments)
        => _parse(assignments.Select(assignment => RoleTokens.TryParseAssignment(assignment, out var role)
            ? Either<ArgumentException, Role>.Right(role)
            : new ArgumentException($"invalid role: {assignment.Namespace}:{assignment.Tag}")));

    private static Either<ArgumentException, ReplaceUserRoles> _parse(
        IEnumerable<Either<ArgumentException, Role>> parsed)
    {
        var roles = new List<Role>();
        foreach (var result in parsed)
        {
            if (result.IsLeft)
                return result.Match(_ => throw new InvalidOperationException(), error => error);
            roles.Add(result.Match(role => role, _ => throw new InvalidOperationException()));
        }
        return new ReplaceUserRoles(roles);
    }
}

internal static class RoleTokens
{
    internal const int MaxFilterRoles = 20;

    internal static string Format(Role role)
        => $"{FormatNamespace(role.Item1)}:{role.Item2}";

    internal static RoleAssignment ToAssignment(Role role)
        => new(FormatNamespace(role.Item1), role.Item2);

    internal static string FormatNamespace(RoleNamespace ns)
        => ns switch
        {
            RoleNamespace.Search => "search",
            RoleNamespace.View => "view",
            RoleNamespace.Edit => "edit",
            RoleNamespace.Special => "special",
            RoleNamespace.EditComment => "edit-comment",
            _ => throw new ArgumentOutOfRangeException(nameof(ns), ns, null)
        };

    internal static bool TryParseNamespace(string value, out RoleNamespace ns)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "search":
                ns = RoleNamespace.Search;
                return true;
            case "view":
                ns = RoleNamespace.View;
                return true;
            case "edit":
                ns = RoleNamespace.Edit;
                return true;
            case "special":
                ns = RoleNamespace.Special;
                return true;
            case "edit-comment":
                ns = RoleNamespace.EditComment;
                return true;
            default:
                ns = default;
                return false;
        }
    }

    internal static bool TryParseToken(string token, out Role role)
    {
        var separator = token.IndexOf(':');
        if (separator <= 0 || separator == token.Length - 1
            || !TryParseNamespace(token[..separator], out var ns))
        {
            role = default;
            return false;
        }

        var tag = token[(separator + 1)..].Trim();
        if (string.IsNullOrWhiteSpace(tag))
        {
            role = default;
            return false;
        }

        role = (ns, tag.ToLowerInvariant());
        return true;
    }

    internal static bool TryParseAssignment(RoleAssignment assignment, out Role role)
    {
        if (!TryParseNamespace(assignment.Namespace, out var ns)
            || string.IsNullOrWhiteSpace(assignment.Tag))
        {
            role = default;
            return false;
        }

        role = (ns, assignment.Tag.Trim().ToLowerInvariant());
        return true;
    }

    internal static Role Normalize(Role role)
        => (role.Item1, role.Item2.Trim().ToLowerInvariant());

    /// <summary>
    /// Parses the admin user-list role filter. Values are space-separated lists of exact
    /// namespace:tag tokens; duplicates are collapsed and all returned roles must be present.
    /// </summary>
    internal static Either<string, IReadOnlyList<Role>> ParseFilter(IEnumerable<string>? values)
    {
        var roles = new List<Role>();
        var seen = new System.Collections.Generic.HashSet<Role>();
        foreach (var value in values ?? [])
        {
            foreach (var token in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!TryParseToken(token, out var role))
                    return $"invalid role: {token}";
                var normalized = Normalize(role);
                if (!seen.Add(normalized))
                    continue;
                roles.Add(normalized);
                if (roles.Count > MaxFilterRoles)
                    return $"too many role filters (maximum {MaxFilterRoles})";
            }
        }
        return roles;
    }
}

/// <summary>
/// Login response.
/// </summary>
/// <param name="Uid">user id</param>
/// <param name="Roles">user roles</param>
/// <param name="Token">user jwt access token</param>
public readonly record struct LoginResponse(Guid Uid, IReadOnlyCollection<Role> Roles, string Token);