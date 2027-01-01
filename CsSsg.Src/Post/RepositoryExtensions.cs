using System.Security.Claims;

using EntityFrameworkCore.Locking;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using MoreLinq;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.Observability;
using CsSsg.Src.SharedTypes;
using static CsSsg.Src.Post.SharedContent;

namespace CsSsg.Src.Post;
using static RepositorySupport;

internal static partial class RepositoryExtensions
{
    extension(AppDbContext ctx)
    {

        /// <summary>
        /// Gets permissions (author and tags) for a slug given user id.
        /// </summary>
        /// <param name="slug">slug (link) of post</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>Post's <see cref="PostPermissions"/> if found, otherwise <c>null</c></returns>
        public async Task<PostPermissions?> GetPermissionsForContentAsync(string slug, CancellationToken token)
            => (await ctx.GetPermissionsForContentWithAuthVersionAsync(slug, Guid.Empty, token)).Permissions;

        /// <summary>
        /// Gets permissions for a slug and joins the viewer's current auth version into the same query.
        /// </summary>
        /// <param name="slug">slug (link) of post</param>
        /// <param name="viewerUid">current user id</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the permissions and the viewer's current auth version, if either exists</returns>
        public Task<(PostPermissions? Permissions, int? ViewerPVer)> GetPermissionsForContentWithAuthVersionAsync(
            string slug, Guid viewerUid, CancellationToken token)
            => SharedContent.GetPermissionsWithAuthVersionAsync<Src.Db.Post, PostTag>(ctx, ctx.Posts, slug,
                viewerUid, token);

        /// <summary>
        /// Gets revisions for content.
        /// </summary>
        /// <param name="slug">slug (link) of post</param>
        /// <param name="cToken">permissions concurrency token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns></returns>
        public async Task<Either<Failure, IEnumerable<IRevisionWithAuthor>>> GetRevisionsForContentAsync(
            string slug, ConcurrencyToken cToken, CancellationToken token)
        {
            var meta = await ctx.Posts.AsNoTracking()
                .Where(p => p.Slug == slug)
                .Select(p => new
                {
                    ContentRevisions = p.ContentRevisions
                        .OrderByDescending(r => r.RevisionNumber)
                        .Select(r => new Revision
                        {
                            Number = r.RevisionNumber,
                            Title = r.DisplayTitle,
                            ContentLength = r.Contents.Length,
                            AuthorHandle = r.Author != null ? r.Author.Email : null!,
                            Created = r.CreatedAt
                        } as IRevisionWithAuthor),
                    p.PVer
                })
                .SingleOrDefaultAsync(token);
            if (meta == null)
                return Failure.NotFound;
            if (meta.PVer != cToken.Value)
                return Failure.Conflict;

            var tagHistories = await ctx.PostTagHistories.AsNoTracking()
                .Where(history => history.Post.Slug == slug)
                .Include(history => history.Items)
                .Include(history => history.Author)
                .OrderByDescending(history => history.RevisionNumber)
                .ToListAsync(token);
            var tagRevisions = tagHistories
                .Select(history => (IRevisionWithAuthor)SharedContent.ToTagRevision(history))
                .ToList();
            var revisions = meta.ContentRevisions.SortedMerge(OrderByDirection.Descending,
                RevisionExtensions.Comparer, tagRevisions).Cast<IRevisionWithAuthor>();
            // we don't have this verbose nonsense if we eagerize it to list instead of returning enumerable
            return Either<Failure, IEnumerable<IRevisionWithAuthor>>.Right(revisions);
        }

        /// <summary>
        /// Lists the content entries available for the given user.
        /// </summary>
        /// <param name="user">user identity of listing accessor (null for anonymous)</param>
        /// <param name="flags">fetch filter (see <see cref="ListingFilter"/>)</param>
        /// <param name="filterTags">secondary filtering tags</param>
        /// <param name="beforeOrAt">(pagination) timestamp to not query more recent than</param>
        /// <param name="limit">(pagination) maximum number of posts</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a List of <see cref="Entry"/> </returns>
        public async Task<List<Entry>> GetAvailableContentAsync(ClaimsPrincipal? user, ListingFilter flags,
            ICollection<string> filterTags, DateTimeOffset beforeOrAt, int limit, CancellationToken token)
        {
            var access = user.ResolveSearchAccess();
            var userId = access.UserId;
            if (userId == Guid.Empty)
                flags |= ListingFilter.Tags;
            var userOnly = (flags & ListingFilter.UserOnly) == ListingFilter.UserOnly;
            var tagsOnly = (flags & ListingFilter.Tags) == ListingFilter.Tags;
            // no anonymous posts so this will be an empty list
            if (userId == Guid.Empty && userOnly)
                return [];

            IReadOnlyList<IRevisionWithAuthor> emptyRevisions = [];

            var writeGroups = access.Viewer.GetRoles(RoleNamespace.Edit).ToList();

            var postsTable = ctx.Posts.AsNoTracking();
            string[] filterTagArray = [.. filterTags];

            IQueryable<Db.Post> postsQuery;
            if (tagsOnly || filterTagArray.Length == 0)
            {
                if (filterTagArray.Length > 0)
                {
                    var filtered = postsTable
                        .WhereHasAnyTag(access.SearchTags)
                        .WhereHasAnyTag(filterTagArray);
                    postsQuery = userOnly
                        ? filtered.Where(p => p.AuthorId == userId)
                        : filtered;
                }
                else if (userOnly)
                {
                    postsQuery = tagsOnly
                        ? postsTable.WhereHasAnyTag(access.SearchTags).Where(p => p.AuthorId == userId)
                        : postsTable.Where(p => p.AuthorId == userId);
                }
                else
                {
                    postsQuery = tagsOnly
                        ? postsTable.WhereHasAnyTag(access.SearchTags)
                        : postsTable.WhereAccessibleBy(access);
                }
            }
            else // case (!tags && filter) means the filter intersects the "traditional" query
            {
                postsQuery = postsTable
                    .WhereAccessibleBy(access)
                    .WhereHasAnyTag(filterTagArray);
            }

            postsQuery = postsQuery
                .Include(p => p.Author)
                .Include(p => p.Tags)
                .Include(p => p.LatestContentRevision)
                .Include(p => p.ContentRevisions)
                .Include(p => p.Comments)
                .Where(p => p.UpdatedAt < beforeOrAt)
                .OrderByDescending(e => e.UpdatedAt)
                .Take(limit);

            var query = postsQuery
                .Select(p => new Entry
                {
                        Slug = p.Slug,
                        LatestTitle = p.LatestContentRevision != null ? p.LatestContentRevision.DisplayTitle : null!,
                        AuthorHandle = p.Author.Email,
                        AccessLevel = p.AuthorId == userId
                            ? AccessLevel.FullControl
                            : writeGroups.Intersect(p.Tags.Select(t => t.Tag)).Any()
                                ? AccessLevel.Write
                                : AccessLevel.Read,
                        Tags = p.Tags.Select(t => t.Tag).ToList(),
                        RevisionCount = p.NumberOfRevisions,
                        Revisions = emptyRevisions,
                        LastModified = p.UpdatedAt,
                        CommentCount = p.Comments.Count,
                });
            var result = await query.ToListAsync(token);
            foreach (var entry in result)
            {
                if (entry.LatestTitle == null)
                    throw new InvalidOperationException($"for slug {entry.Slug} we have a null LatestRevision");
            }
            return result;
        }

        /// <summary>
        /// Queries modify timestamp for slug.
        /// </summary>
        /// <param name="slug">slug name</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>an Optional of <see cref="DateTimeOffset"/> or <c>None</c></returns>
        public Task<Option<DateTimeOffset>> GetModifyTimeAsync(string slug, CancellationToken token)
            => SharedContent.GetModifyTimeAsync(ctx, ctx.Posts, slug, token);

        /// <summary>
        /// Fetches the content. Will fail if post is missing.
        /// </summary>
        /// <param name="slug">slug (link) of post</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <param name="revision">optional revision number</param>
        /// <returns>
        /// the result of fetching, <see cref="Either"/> <see cref="Failure"/> or <see cref="PostContents"/>
        /// </returns>
        public async Task<Either<Failure, PostContents>> GetContentAsync(string slug, ConcurrencyToken cToken,
            CancellationToken token, int revision = 0)
        {
            if (revision < 0)
                return Failure.NotFound;
            var query = ctx.Posts.AsNoTracking()
                .Where(p => p.Slug == slug)
                .Include(p => p.ContentRevisions);

            var row = await query.Select(p =>
                new
                {
                    Revision = p.ContentRevisions
                        // projection unfilters the include so have to filter here
                        .Where(r =>
                            revision > 0
                                ? r.RevisionNumber == revision
                                : r.Id == p.LatestContentRevisionId)
                        .Select(r => new
                        {
                            Title = r.DisplayTitle,
                            r.RevisionNumber,
                            Contents = r.Contents,
                            ModifyTime = r.UpdatedAt,
                        }).FirstOrDefault(),
                    CToken = p.PVer,
                    Comments = p.Comments.Select(c => new
                    {
                        c.Id,
                        c.PostId,
                        c.InReplyToId,
                        c.AuthorId,
                        AuthorHandle = c.Author.Email,
                        LatestContents = c.LatestContentRevision != null
                            ? c.LatestContentRevision.Contents
                            : null,
                        c.UpdatedAt,
                        RevisionCount = c.NumberOfRevisions,
                        c.IsRedacted,
                    }).ToList()
                })
                .SingleOrDefaultAsync(token);
            if (row is null)
                return Failure.NotFound;
            if (row.CToken != cToken.Value)
                return Failure.Conflict;

            var data = row.Revision;
            if (data == null)
            {
                if (revision > 0)
                    return Failure.NotFound;
                throw new InvalidOperationException($"for slug {slug} we have a null LatestRevision");
            }

            var comments = row.Comments.Select(c =>
                new Comment(
                    Id: c.Id,
                    PostId: c.PostId,
                    InReplyToId: c.InReplyToId,
                    AuthorId: c.AuthorId,
                    AuthorHandle: c.AuthorHandle,
                    LatestContents: c.LatestContents
                                     ?? throw RepositorySupport.UnexpectedNullCommentLatestRevision(c.Id),
                    LastModified: c.UpdatedAt,
                    RevisionCount: c.RevisionCount,
                    Revisions: []
                )
                {
                    IsRedacted = c.IsRedacted
                }).ToList();

            return new PostContents(data.Title, data.Contents, comments.ToCommentTree(), data.ModifyTime);
        }

        /// <summary>
        /// Creates a new blog post in the database. A slug conflict is resolved by a database trigger that
        /// appends a V7 UUID; the resolved slug is read back before returning. Constraint failure errors are
        /// propagated in the return value.
        /// </summary>
        /// <param name="userId">user id of author</param>
        /// <param name="contents">post contents</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        /// the result of inserting, <see cref="Either"/> <see cref="Failure"/> or inserted slug name
        /// </returns>
        /// <exception cref="InvalidOperationException">
        /// if an internal error occurs during duplicate handling
        /// </exception>
        public async Task<Either<Failure, InsertResult>> CreateContentAsync(Guid userId, Contents contents,
            CancellationToken token, string? slugOverride = null)
        {
            using var operation = RepositoryOperation.Start("repo.post.create", "insert");
            var toInsert = contents.ToDbRow(userId);
            if (slugOverride is not null)
            {
                if (slugOverride.Length > RepositoryConstants.POST_SLUG_MAXLEN)
                {
                    operation.SetResult(Failure.TooLong);
                    return Failure.TooLong;
                }
                toInsert.Slug = slugOverride;
            }
            var validity = toInsert.CheckValidity();
            if (validity is not null)
            {
                operation.SetResult(validity.Value);
                return validity.Value;
            }

            var didResolveDuplicate = false;

            var insertResult = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                didResolveDuplicate = await DoCreateSlugInsideTransactionAsync(toInsert,
                    ctx.TryToInsertContentAsync, token);
            }, token);

            var result = insertResult.ToEither(new InsertResult(toInsert.Slug, didResolveDuplicate)).Swap();
            operation.SetResult(result);
            return result;
        }

        /// <summary>
        /// Tries to insert a Post (with cancellation).
        /// </summary>
        /// <param name="post">the post to insert</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred; otherwise <c>None</c> with the slug resolved</returns>
        private async Task<Option<Failure>> TryToInsertContentAsync(Src.Db.Post post, CancellationToken token)
        {
            if (post.ContentRevisions.Count != 1)
                throw new InvalidOperationException("an initial revision must be supplied");
            return await SharedContent.TryInsertWithSlugReadbackAsync(ctx, ctx.Posts, post, token);
        }

        /// <summary>
        ///     Updates the display title and/or contents of a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="contents">post contents</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public async Task<Option<Failure>> UpdateContentAsync(Guid userId, string slug, Contents contents,
            ConcurrencyToken cToken, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.post.update", "update");
            var result = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                var postRow = await SharedContent.RequireForUpdateAsync(ctx, ctx.Posts, slug, cToken, token);

                var revRow = new PostRevision
                {
                    DisplayTitle = contents.Title,
                    Contents = contents.Body,
                    AuthorId = userId
                };

                postRow.ContentRevisions.Add(revRow);
                await ctx.SaveChangesAsync(token);

                // the revision insert trigger updates the post's latest-revision pointer and num_revs
                ctx.ChangeTracker.Clear();
            }, token);
            operation.SetResult(result);
            return result;
        }

        /// <summary>
        ///     Renames the slug for a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id of post renamer</param>
        /// <param name="oldSlug">old slug name</param>
        /// <param name="newSlug">new slug name</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the result of updating with duplicate slug resolution,
        ///     <see cref="Either"/> <see cref="Failure"/> or new slug name
        /// </returns>
        public Task<Either<Failure, string>> UpdateSlugAsync(Guid userId, string oldSlug, string newSlug,
            ConcurrencyToken cToken, CancellationToken token)
            =>  ctx.DoUpdateSlugAsync(ctx.Posts, userId, oldSlug, newSlug,
                    cToken, token);

        /// <summary>
        ///     Modifies the tags of a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="tags">the new <see cref="IManageCommand.PostTags"/> to set</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public Task<Option<Failure>> UpdatePermissionsAsync(Guid userId, string slug,
            IManageCommand.PostTags tags, ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoReplaceTagsAsync("csssg_replace_post_tags", userId, slug, tags, cToken, token);

        /// <summary>
        ///     Modifies the author of a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        ///     New author is returned on success.
        /// </summary>
        /// <param name="userId">user id of author updater</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="newUserEmail">email of new author</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the result of changing author,
        ///     <see cref="Either"/> <see cref="Failure"/> or new author's <see cref="Guid"/>
        /// </returns>
        public Task<Either<Failure, Guid>> UpdateAuthorAsync(Guid userId, string slug,
            string newUserEmail, ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoUpdateAuthorAsync(ctx.Posts, userId, slug, newUserEmail, cToken, token);

        /// <summary>
        ///     Prunes all non-latest content revisions and tag history for a post, preserving the latest revision
        ///     and the monotonic revision sequence.
        /// </summary>
        /// <param name="slug">slug of post to prune</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public async Task<Option<Failure>> PrunePostRevisionsAsync(string slug, ConcurrencyToken cToken,
            CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.post.prune", "delete");
            var result = await SharedContentPrune.PruneContentRevisionsAsync<Src.Db.Post, Src.Db.PostRevision>(
                ctx, ctx.Posts, slug, cToken,
                async (postId, latestRevisionId, ct) =>
                {
                    await ctx.PostRevisions
                        .Where(r => r.PostId == postId && r.Id != latestRevisionId)
                        .ExecuteDeleteAsync(ct);
                    await ctx.PostTagHistories
                        .Where(h => h.PostId == postId)
                        .ExecuteDeleteAsync(ct);
                    ctx.ChangeTracker.Clear();
                }, token);
            operation.SetResult(result);
            return result;
        }

        /// <summary>
        ///     Deletes a post by slug.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public async Task<Option<Failure>> DeleteContentAsync(Guid userId, string slug, ConcurrencyToken cToken,
            CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.post.delete", "delete");
            var result = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                // fetch the row and optimistic concurrency tokens only; we will use raw sql for the delete because
                // EF's change tracker doesn't like the weak circular reference and this will avoid an unnecessary
                // UPDATE whose only role is to set a FK ID to NULL to kill a dependency
                var row = await ctx.Posts
                    .AsNoTracking()
                    .Where(p => p.Slug == slug)
                    .ForUpdate()
                    .Select(p => new { p.Id, p.PVer })
                    .SingleOrDefaultAsync(token);

                if (row is null)
                    throw new FailureException(Failure.NotFound);
                if (row.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                await ctx.Database.ExecuteSqlAsync($"DELETE FROM posts WHERE id={row.Id}", token);
            }, token);
            operation.SetResult(result);
            return result;
        }
    }
}
