using System.Security.Claims;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;

namespace CsSsg.Src.Post;

/// <summary>
/// Resolved viewer identity and search-role tags used by both listing and search accessibility filters.
/// </summary>
internal readonly record struct SearchAccessScope(
    ClaimsPrincipal Viewer, Guid UserId, string[] SearchTags);

internal static class PostSearchAccessExtensions
{
    extension(ClaimsPrincipal? user)
    {
        internal SearchAccessScope ResolveSearchAccess()
        {
            ClaimsPrincipal viewer;
            if (user.TryGetUidAndSave(out var uid))
                viewer = user!;
            else
            {
                viewer = AuthenticationExtensions.NullUser;
                uid = Guid.Empty;
            }
            return new SearchAccessScope(
                viewer, uid, [.. viewer.GetRoles(RoleNamespace.Search).Distinct()]);
        }
    }

    extension(IQueryable<Db.Post> posts)
    {
        /// <summary>
        /// Single accessibility predicate shared by listing and search: own posts or a post tag matched by one
        /// of the viewer's current search-role tags.
        /// </summary>
        internal IQueryable<Db.Post> WhereAccessibleBy(SearchAccessScope scope)
        {
            var userId = scope.UserId;
            var searchTags = scope.SearchTags;
            return posts.Where(p => p.AuthorId == userId
                || p.Tags.Any(t => searchTags.Contains(t.Tag)));
        }

        internal IQueryable<Db.Post> WhereHasAnyTag(IReadOnlyCollection<string> tags)
        {
            string[] tagArray = [.. tags];
            return posts.Where(p => p.Tags.Any(t => tagArray.Contains(t.Tag)));
        }
    }
}
