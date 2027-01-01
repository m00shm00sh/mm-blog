using System.Security.Claims;
using CsSsg.Src.Auth;
using EntityFrameworkCore.Locking;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

using CsSsg.Src.Db;
using CsSsg.Src.Observability;
using CsSsg.Src.Post;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.User;
using static RepositoryConstants;
using static RepositorySupport;
using Role = (RoleNamespace, string);

internal static class RepositoryExtensions
{
    extension(AppDbContext ctx)
    {
        /// <summary>
        /// Creates a new user for a given <see cref="Request"/>.
        /// </summary>
        /// <param name="request">user details</param>
        /// <param name="passwordSvc">password hashing service</param>
        /// <param name="token">async cancellation token</param>
        /// <param name="includeDefaultRoles">whether to seed the default user roles</param>
        /// <param name="roleActorId">optional actor recorded as the author of the initial role revision</param>
        /// <returns>
        ///     the result of inserting, <see cref="Either"/> <see cref="Failure"/> or created <see cref="Guid"/>
        /// </returns>
        public async Task<Either<Failure, UserClaims>> CreateUserAsync(Request request,
            IPasswordHasher passwordSvc, CancellationToken token, bool includeDefaultRoles = true,
            Guid? roleActorId = null)
        {
            var row = await request.ToDbRow(passwordSvc);
            var validity = row.CheckValidity();
            if (validity is not null)
                return validity.Value;

            if (includeDefaultRoles)
            {
                foreach (var (ns, tag) in DefaultRoles)
                    row.Tags.Add(new UserRole
                    {
                        Namespace = ns,
                        Tag = tag
                    });
            }
            row.PVer = 1;
            var result = await ctx.ExecuteFailableTransactionAsync(async ct =>
            {
                // seeding the default roles is part of creating the user, not a permission change; without these
                // flags the role triggers would advance pver to 2 and record one revision per inserted role
                await ctx.SetTransactionConfigAsync("cs_sg.suppress_role_pver_bump", "on", ct);
                await ctx.SetTransactionConfigAsync("cs_sg.suppress_role_history", "on", ct);
                await ctx.Users.AddAsync(row, ct);
                if ((await ctx.TryToCommitChangesAsync(ct)).ToNullable() is { } failure)
                    throw new FailureException(failure);

                await ctx.Database.ExecuteSqlAsync(
                    $"SELECT csssg_seed_user_role_history({row.Id}, {roleActorId})", ct);
            }, token);
            var claims = new UserClaims(row.Id, row.Tags.Select(r => (r.Namespace, r.Tag)).ToList(), row.PVer);
            return result.ToEither(claims).Swap();
        }

        /// <summary>
        /// Logs in a user, returning either the found UUID or failure.
        /// </summary>
        /// <param name="req">user details</param>
        /// <param name="passwordSvc">password hashing service</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the result of login,
        ///     <see cref="Either"/> <see cref="Failure"/> or the authenticated user <see cref="UserClaims"/>
        /// </returns>
        public async Task<Either<Failure, UserClaims>> LoginUserAsync(Request req,
            IPasswordHasher passwordSvc, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.user.login", "select");
            var result = await ctx._doLoginUserAsync(req, passwordSvc, token);
            operation.SetResult(result);
            return result;
        }

        /// Finds user id by email alone. <b>This bypasses password checking and must be treated with care.</b>
        internal async Task<Either<Failure, Guid>> FindUserByEmailAsync(string email, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.user.find_by_email", "select");
            var result = await ctx._doLoginUserAsync(new Request
                {
                    Email = email,
                    // ReSharper disable once NullableWarningSuppressionIsUsed
                    Password = null!
                }, passwordSvc: null, token: token, checkPassword: false, includeRoles: false)
                .MapAsync(uc => uc.Id);
            operation.SetResult(result);
            return result;
        }

        private async Task<Either<Failure, UserClaims>> _doLoginUserAsync(Request request,
            IPasswordHasher? passwordSvc, CancellationToken token, bool checkPassword = true,
            bool includeRoles = true)
        {
            var query = ctx.Users.Where(u => u.Email == request.Email);
            if (includeRoles)
                query = query.Include(u => u.Tags);
            var row = await query
                .Select(u => new
                {
                    u.Id,
                    Roles = includeRoles ? u.Tags.Select(r => new { r.Namespace, r.Tag }) : null,
                    u.PassV2,
                    u.PVer
                })
                .SingleOrDefaultAsync(token);
            if (row is null)
                return Failure.NotFound;
            if (checkPassword)
            {
                if (passwordSvc is null)
                    throw new InvalidOperationException("password service is required when checking passwords");
                if (!await passwordSvc.VerifyHashString(request.Password, row.PassV2))
                    return Failure.NotPermitted;
            }
            var roles = row.Roles?.Select(Role (r) => (r.Namespace, r.Tag)).ToList() ?? [];
            return new UserClaims(row.Id, roles, row.PVer);
        }

        /// <summary>
        /// Finds a <see cref="UserEntry"/> for a given email, if one exists.
        /// </summary>
        /// <param name="email">user email to query</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the <see cref="UserEntry"/>, if one exists, otherwise <c>None</c></returns>
        public async Task<Option<UserEntry>> FindEntryForUserByEmailAsync(string email, CancellationToken token)
        {
            var row = await ctx.Users
                .Include(u => u.Tags)
                .FirstOrDefaultAsync(u => u.Email == email, token);
            return row is null ? Option<UserEntry>.None : Option<UserEntry>.Some(_toUserEntry(row));
        }

        /// <summary>
        /// Finds a <see cref="UserEntry"/> for a given <see cref="Guid"/>, if one exists.
        /// </summary>
        /// <param name="userId">user id to query</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the <see cref="UserEntry"/>, if one exists, otherwise <c>None</c></returns>
        public async Task<Option<UserEntry>> FindEntryForUserAsync(Guid userId, CancellationToken token)
        {
            var row = await ctx.Users
                .Include(u => u.Tags)
                .FirstOrDefaultAsync(u => u.Id == userId, token);
            return row is null ? Option<UserEntry>.None : Option<UserEntry>.Some(_toUserEntry(row));
        }

        /// <summary>
        /// Lists users that hold all of the requested roles, ordered by email for keyset pagination.
        /// </summary>
        /// <param name="requiredRoles">normalized roles that every returned user must have</param>
        /// <param name="afterEmail">optional exclusive email cursor from the previous page</param>
        /// <param name="limit">maximum number of users to return</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the current page of users and whether another page exists</returns>
        public async Task<(IReadOnlyList<UserEntry> Users, bool HasMore)> ListUsersAsync(
            IReadOnlyCollection<Role> requiredRoles, string? afterEmail, int limit, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.user.admin_list", "select");
            var query = ctx.Users.AsNoTracking()
                .Where(u => u.Id != AdminProvisioning.ProvisioningActorId);
            foreach (var (ns, tag) in requiredRoles)
            {
                var roleNamespace = ns;
                var roleTag = tag;
                query = query.Where(u => u.Tags.Any(t =>
                    t.Namespace == roleNamespace && t.Tag == roleTag));
            }
            if (afterEmail is not null)
            {
                query = query.Where(u => string.Compare(u.Email, afterEmail) > 0);
            }
            var rows = await query
                .OrderBy(u => u.Email)
                .Take(limit + 1)
                .Select(u => new
                {
                    u.Id,
                    u.Email,
                    u.CreatedAt,
                    u.UpdatedAt,
                    Roles = u.Tags
                        .OrderBy(t => t.Namespace)
                        .ThenBy(t => t.Tag)
                        .Select(t => new { t.Namespace, t.Tag })
                        .ToList()
                })
                .ToListAsync(token);
            var hasMore = rows.Count > limit;
            if (hasMore)
                rows.RemoveAt(limit);
            var users = rows.Select(u => new UserEntry
            {
                Id = u.Id,
                Email = u.Email,
                CreatedAt = u.CreatedAt,
                UpdatedAt = u.UpdatedAt,
                Roles = u.Roles.Select(r => (r.Namespace, r.Tag)).ToList()
            }).ToList();
            operation.SetResult("success");
            return (users, hasMore);
        }

        /// <summary>
        /// Queries article and media counts and storage totals for the requested users.
        /// </summary>
        /// <param name="userIds">user ids to include in the result</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     a map from each requested user id to its usage; users without content map to zero usage
        /// </returns>
        public async Task<IReadOnlyDictionary<Guid, UserUsage>> GetUsageForUsersAsync(
            IReadOnlyCollection<Guid> userIds, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.user.usage", "select");
            var ids = userIds.Distinct().ToArray();
            var result = ids.ToDictionary(id => id, _ => default(UserUsage));
            if (ids.Length == 0)
            {
                operation.SetResult("success");
                return result;
            }

            const string query =
                """
                WITH requested AS (
                    SELECT unnest(@user_ids) AS user_id
                ),
                post_usage AS (
                    SELECT p.author_id AS user_id,
                           COUNT(DISTINCT p.id)::integer AS article_count,
                           COALESCE(SUM(length(r.contents)), 0)::bigint AS article_chars,
                           COALESCE(SUM(octet_length(r.contents)), 0)::bigint AS article_bytes
                    FROM posts p
                    LEFT JOIN post_revisions r ON r.post_id = p.id
                    WHERE p.author_id = ANY(@user_ids)
                    GROUP BY p.author_id
                ),
                media_usage AS (
                    SELECT m.author_id AS user_id,
                           COUNT(DISTINCT m.id)::integer AS media_count,
                           COALESCE(SUM(r.content_length), 0)::bigint AS media_bytes
                    FROM media m
                    LEFT JOIN media_revisions r ON r.media_id = m.id
                    WHERE m.author_id = ANY(@user_ids)
                    GROUP BY m.author_id
                )
                SELECT requested.user_id AS user_id,
                       COALESCE(post_usage.article_count, 0) AS article_count,
                       COALESCE(post_usage.article_chars, 0) AS article_chars,
                       COALESCE(post_usage.article_bytes, 0) AS article_bytes,
                       COALESCE(media_usage.media_count, 0) AS media_count,
                       COALESCE(media_usage.media_bytes, 0) AS media_bytes
                FROM requested
                LEFT JOIN post_usage ON post_usage.user_id = requested.user_id
                LEFT JOIN media_usage ON media_usage.user_id = requested.user_id
                """;
            var conn = await ctx.GetPostgresConnectionAsync(token);
            await using var cmd = new NpgsqlCommand(query, conn);
            cmd.Parameters.AddWithValue("user_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var userId = reader.GetGuid(reader.GetOrdinal("user_id"));
                result[userId] = new UserUsage(
                    reader.GetInt32(reader.GetOrdinal("article_count")),
                    reader.GetInt64(reader.GetOrdinal("article_chars")),
                    reader.GetInt64(reader.GetOrdinal("article_bytes")),
                    reader.GetInt32(reader.GetOrdinal("media_count")),
                    reader.GetInt64(reader.GetOrdinal("media_bytes")));
            }

            operation.SetResult("success");
            return result;
        }

        /// <summary>
        /// Fetches the role revision history of a user, newest first.
        /// </summary>
        /// <param name="userId">user id whose history will be fetched</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the user's role revisions, or <see cref="Failure.NotFound"/> if the user does not exist
        /// </returns>
        public async Task<Either<Failure, IReadOnlyCollection<TagRevision>>> GetRoleHistoryForUserAsync(
            Guid userId, CancellationToken token)
        {
            var row = await ctx.Users.AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new
                {
                    Histories = u.RoleHistories
                        .OrderByDescending(h => h.RevisionNumber)
                        .Select(h => new
                        {
                            Number = h.RevisionNumber,
                            // the initial revision is system-authored
                            AuthorHandle = h.Author != null ? h.Author.Email : null!,
                            h.CreatedAt,
                            Deleted = h.Items
                                .Where(i => i.Type == TagHistoryItemType.Del)
                                .Select(i => new { i.Namespace, i.Tag })
                                .ToList(),
                            Added = h.Items
                                .Where(i => i.Type == TagHistoryItemType.Add)
                                .Select(i => new { i.Namespace, i.Tag })
                                .ToList()
                        })
                        .ToList()
                })
                .SingleOrDefaultAsync(token);
            if (row is null)
                return Failure.NotFound;

            return row.Histories.Select(h => new TagRevision(
                    h.Number,
                    h.AuthorHandle,
                    h.CreatedAt,
                    h.Deleted.Select(i => RoleTokens.Format((i.Namespace, i.Tag))).ToList(),
                    h.Added.Select(i => RoleTokens.Format((i.Namespace, i.Tag))).ToList()))
                .ToList();
        }

        /// <summary>
        /// Replaces all roles of a user. This is the lower-level operation used by the public role update
        /// and by out-of-band grants. Setting the existing role set is a no-op and does not bump pver.
        /// </summary>
        /// <param name="userId">user id whose roles will be replaced</param>
        /// <param name="roles">complete desired role set</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public Task<Option<Failure>> SetUserRolesAsync(Guid userId, IReadOnlyCollection<Role> roles,
            CancellationToken token)
            => ctx.SetUserRolesAsync(userId, roles, actorId: null, token);

        /// <summary>
        /// Replaces all roles of a user and records the acting user in the role revision history.
        /// </summary>
        /// <param name="userId">user id whose roles will be replaced</param>
        /// <param name="roles">complete desired role set</param>
        /// <param name="actorId">user id of the admin performing the change, if any</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public Task<Option<Failure>> SetUserRolesAsync(Guid userId, IReadOnlyCollection<Role> roles,
            Guid? actorId, CancellationToken token)
            => ctx.ExecuteFailableTransactionAsync(async ct =>
            {
                var result = await ctx._replaceUserRolesInDatabaseAsync(userId, roles, actorId, ct);
                result.IfSome(failure => throw new FailureException(failure));
            }, token);

        /// <summary>
        /// Applies a role set through the database function that locks the user row and owns the pver bump.
        /// Must be called inside an existing transaction.
        /// </summary>
        private async Task<Option<Failure>> _replaceUserRolesInDatabaseAsync(Guid userId,
            IReadOnlyCollection<Role> roles, Guid? actorId, CancellationToken token)
        {
            var normalized = roles.Select(RoleTokens.Normalize).Distinct().ToArray();
            var namespaces = normalized.Select(role => _toDbRoleNamespace(role.Item1)).ToArray();
            var tags = normalized.Select(role => role.Item2).ToArray();
            var conn = await ctx.GetPostgresConnectionAsync(token);
            await using var cmd = new NpgsqlCommand(
                "SELECT csssg_replace_user_roles(@user_id, @actor, @namespaces, @tags)", conn);
            cmd.Parameters.AddWithValue("user_id", userId);
            cmd.Parameters.AddWithValue("actor", NpgsqlDbType.Uuid,
                actorId is { } id ? id : DBNull.Value);
            cmd.Parameters.AddWithValue("namespaces",
                NpgsqlDbType.Array | NpgsqlDbType.Text, namespaces);
            cmd.Parameters.AddWithValue("tags", NpgsqlDbType.Array | NpgsqlDbType.Text, tags);
            var result = await cmd.ExecuteScalarAsync(token);
            if (result is not int code)
                throw new InvalidOperationException(
                    $"unexpected result from csssg_replace_user_roles: {result ?? "null"}");
            if (code == -1)
                return Failure.NotFound;

            // the function changed pver outside EF; drop tracked copies so later reads in this context are fresh
            ctx.ChangeTracker.Clear();
            return Option<Failure>.None;
        }

        private static string _toDbRoleNamespace(RoleNamespace ns)
            => ns switch
            {
                RoleNamespace.Search => "search",
                RoleNamespace.View => "view",
                RoleNamespace.Edit => "edit",
                RoleNamespace.Special => "special",
                RoleNamespace.EditComment => "edit_comment",
                _ => throw new ArgumentOutOfRangeException(nameof(ns), ns, null)
            };

        /// <summary>
        /// Replaces the non-admin roles of a user. Admin roles are managed separately and are preserved.
        /// </summary>
        /// <param name="targetEmail">email of the user whose roles will be replaced</param>
        /// <param name="desiredRoles">new non-admin roles</param>
        /// <param name="actorId">user id of the admin performing the change</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public Task<Option<Failure>> ReplaceUserRolesAsync(string targetEmail,
            IReadOnlyCollection<Role> desiredRoles, Guid actorId, CancellationToken token)
            => ctx.ExecuteFailableTransactionAsync(async ct =>
            {
                var row = await ctx.Users
                    .Include(u => u.Tags)
                    .Where(u => u.Email == targetEmail)
                    .ForUpdate()
                    .SingleOrDefaultAsync(ct);
                if (row is null)
                    throw new FailureException(Failure.NotFound);

                var finalRoles = row.Tags
                    .Where(t => IsAdminRole((t.Namespace, t.Tag)))
                    .Select(Role (t) => (t.Namespace, t.Tag))
                    .Concat(desiredRoles
                        .Select(RoleTokens.Normalize)
                        .Where(role => !IsAdminRole(role)))
                    .ToHashSet();
                var result = await ctx._replaceUserRolesInDatabaseAsync(row.Id, finalRoles, actorId, ct);
                result.IfSome(failure => throw new FailureException(failure));
            }, token);

        /// <summary>
        /// Updates user details for given user <see cref="Guid"/>.
        /// </summary>
        /// <param name="userId">user id to modify</param>
        /// <param name="newDetails">new user details</param>
        /// <param name="passwordSvc">password hashing service</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public async Task<Option<Failure>> UpdateUserAsync(Guid userId, Request newDetails,
            IPasswordHasher passwordSvc, CancellationToken token)
        {
            var newRow = await newDetails.ToDbRow(passwordSvc);
            var validity = newRow.CheckValidity();
            if (validity is not null)
                return validity.Value;
            var row = await ctx.Users.FindAsync([userId], token);
            if (row is null)
                return Failure.NotFound;
            row.Email = newRow.Email;
            row.PassV2 = newRow.PassV2;
            var result = await ctx.TryToCommitChangesAsync(token);
            return result;
        }

        /// <summary>
        /// Deletes the user associated with the user <see cref="Guid"/>.
        /// </summary>
        /// <param name="userId">user id to delete</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public async Task<Option<Failure>> DeleteUserAsync(Guid userId, CancellationToken token)
        {
            var row = await ctx.Users.FindAsync([userId], token);
            if (row is null)
                return Failure.NotFound;
            ctx.Users.Remove(row);
            var result = await ctx.TryToCommitChangesAsync(token);
            return result;
        }

        /// <summary>
        /// Checks if user can create new content.
        /// </summary>
        /// <param name="user">user identity to query</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>whether the user can create new content</returns>
        public ValueTask<bool> DoesUserHaveCreatePermissionAsync(ClaimsPrincipal user, CancellationToken token)
            => new(HasSpecialRole(user, TAG_SPECIAL_CREATE_POST));

        /// <summary>
        /// Checks if user can create new media.
        /// </summary>
        /// <param name="user">user identity to query</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>whether the user can create new content</returns>
        public ValueTask<bool> DoesUserHaveCreateMediaPermissionAsync(ClaimsPrincipal user,
            CancellationToken token)
            => new(HasSpecialRole(user, TAG_SPECIAL_CREATE_MEDIA));

        /// <summary>
        /// Fetches user max upload size.
        /// </summary>
        /// <param name="user">user identity to query</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>upload file limit</returns>
        public ValueTask<int> GetUserMediaUploadSizeLimitAsync(ClaimsPrincipal user, CancellationToken token)
            => new(GetSpecialRoleValue(user, TAG_SPECIAL_BIG_UPLOAD));
    }
}
