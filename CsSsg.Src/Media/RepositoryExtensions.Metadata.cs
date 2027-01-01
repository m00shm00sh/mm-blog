using System.Security.Claims;

using EntityFrameworkCore.Locking;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using MoreLinq;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.Observability;
using CsSsg.Src.Post;
using CsSsg.Src.Storage;
using static CsSsg.Src.Media.RepositorySupport;
using static CsSsg.Src.Post.IManageCommand;
using static CsSsg.Src.Post.RepositorySupport;
using static CsSsg.Src.Post.SharedContent;
using static CsSsg.Src.Post.SharedContentFiles;
using IRevisionWithAuthor = CsSsg.Src.Post.IRevisionWithAuthor;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Media;

internal static partial class RepositoryExtensions
{
    extension(AppDbContext ctx)
    {
        /// <summary>
        /// Gets metadata for a slug given user id.
        /// </summary>
        /// <param name="slug">slug (link) of post</param>
        /// <param name="token">async cancellation token</param>
        /// <param name="resolveAuthor">resolve author handle</param>
        /// <param name="expandRevisions">expand revisions</param>
        /// <returns>Media's <see cref="AccessLevel"/> if found, otherwise <c>null</c></returns>
        public async Task<(Entry, ConcurrencyToken)?> GetMetadataForMediaAsync(string slug, CancellationToken token,
            bool resolveAuthor = true, bool expandRevisions = false)
        {
            IReadOnlyList<IRevisionWithAuthor> emptyRevisions = [];

            IQueryable<Medium> query = ctx.Media.AsNoTracking()
                .Where(m => m.Slug == slug)
                .Include(p => p.Tags)
                .Include(m => m.LatestContentRevision);
            if (resolveAuthor)
                query = query.Include(p => p.Author);
            if (expandRevisions)
                query = query
                    .Include(m => m.ContentRevisions)
                    .ThenInclude(r => r.Author);

            var row = await query.Select(m => new
                {
                    m.AuthorId,
                    AuthorHandle = resolveAuthor ? m.Author.Email : null!,
                    ContentType = m.LatestContentRevision != null ? m.LatestContentRevision.ContentType : null!,
                    Size = m.LatestContentRevision != null ? (long?)m.LatestContentRevision.ContentLength : null,
                    TotalSize = (long?)m.ContentRevisions.Sum(r => (long)r.ContentLength) ?? 0,
                    m.UpdatedAt,
                    Tags = m.Tags.Select(t => t.Tag).ToList(),
                    ContentRevisions = expandRevisions
                        ? m.ContentRevisions
                            .OrderByDescending(r => r.RevisionNumber)
                            .Select(r => new ContentRevision
                            {
                                Number = r.RevisionNumber,
                                ContentType = r.ContentType,
                                Size = r.ContentLength,
                                AuthorHandle = r.Author != null ? r.Author.Email : null!,
                                Created = r.CreatedAt
                            } as IRevisionWithAuthor)
                        : emptyRevisions,
                    ConcurrencyToken = new ConcurrencyToken(m.PVer)
                })
                .SingleOrDefaultAsync(cancellationToken: token);
            if (row is null)
                return null;

            if (row.ContentType == null || row.Size == null)
                throw new InvalidOperationException($"latest revision is null for slug {slug}");

            IReadOnlyList<IRevisionWithAuthor> tagRevisions = [];
            if (expandRevisions)
            {
                var tagHistories = await ctx.MediaTagHistories.AsNoTracking()
                    .Where(history => history.Media.Slug == slug)
                    .Include(history => history.Items)
                    .Include(history => history.Author)
                    .OrderByDescending(history => history.RevisionNumber)
                    .ToListAsync(token);
                tagRevisions = tagHistories
                    .Select(history => (IRevisionWithAuthor)SharedContent.ToTagRevision(history))
                    .ToList();
            }

            var entry = new Entry
            {
                ContentType = row.ContentType,
                // we need AuthorId for the authorization filter but AuthorHandle for listing/stats/manage endpoints
                AuthorId = row.AuthorId,
                AuthorHandle = row.AuthorHandle,
                Size = row.Size.Value,
                TotalSize = row.TotalSize,
                Tags = row.Tags,
                LastModified = row.UpdatedAt,
                Revisions = row.ContentRevisions.SortedMerge(OrderByDirection.Descending,
                    RevisionExtensions.Comparer, tagRevisions).Cast<IRevisionWithAuthor>()
            };
            return (entry, row.ConcurrencyToken);
        }

        /// <summary>
        /// Gets media permissions for a slug and joins the viewer's current auth version into the same query.
        /// </summary>
        /// <param name="slug">slug name</param>
        /// <param name="viewerUid">current user id</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the permissions and the viewer's current auth version, if either exists</returns>
        public Task<(PostPermissions? Permissions, int? ViewerPVer)> GetPermissionsForMediaWithAuthVersionAsync(
            string slug, Guid viewerUid, CancellationToken token)
            => SharedContent.GetPermissionsWithAuthVersionAsync<Medium, MediaTag>(ctx, ctx.Media, slug,
                viewerUid, token);

        /// <summary>
        /// Queries modify timestamp for slug.
        /// </summary>
        /// <param name="slug">slug name</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>an Optional of <see cref="DateTime"/> or <c>None</c></returns>
        public Task<Option<DateTimeOffset>> GetModifyTimeForMediaAsync(string slug, CancellationToken token)
            => SharedContent.GetModifyTimeAsync(ctx, ctx.Media, slug, token);

        /// <summary>
        /// Lists the content entries owned by the given user.
        /// </summary>
        /// <param name="user">user identity of listing accessor</param>
        /// <param name="filterTags">secondary filtering tags</param>
        /// <param name="beforeOrAt">(pagination) timestamp to not query more recent than</param>
        /// <param name="limit">(pagination) maximum number of posts</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a List of <see cref="Entry"/> </returns>
        public async Task<List<Entry>> GetAllMediaForOwnerAsync(ClaimsPrincipal user, ICollection<string> filterTags,
            DateTimeOffset beforeOrAt, int limit, CancellationToken token)
        {
            if (!user.TryGetUidAndSave(out var userId))
                return [];

            var query = ctx.Media.AsNoTracking()
                    .Include(m => m.Tags)
                    .Include(m => m.Author)
                as IQueryable<Medium>;
            if (filterTags.Count > 0)
                query = query.Where(m => m.Tags.Count(t => filterTags.Contains(t.Tag)) > 0);

            query = query
                .Where(m => m.UpdatedAt < beforeOrAt)
                .Where(m => m.AuthorId == userId)
                .Include(m => m.ContentRevisions)
                .Include(m => m.LatestContentRevision)
                .OrderByDescending(e => e.UpdatedAt)
                .Take(limit);

            var result = await query.Select(m => new Entry
                {
                    Slug = m.Slug,
                    ContentType = m.LatestContentRevision != null ? m.LatestContentRevision.ContentType : null!,
                    Size = m.LatestContentRevision != null ? m.LatestContentRevision.ContentLength : -1,
                    TotalSize = (long?)m.ContentRevisions.Sum(r => (long)r.ContentLength) ?? 0,
                    AuthorHandle = m.Author.Email,
                    AccessLevel = AccessLevel.FullControl,
                    Tags = m.Tags.Select(t => t.Tag).ToList(),
                    LastModified = m.UpdatedAt,
                    RevisionCount = m.NumberOfRevisions
                }
            ).ToListAsync(token);
            foreach (var entry in result)
            {
                if (entry.Size < 0)
                    throw new InvalidOperationException($"for slug {entry.Slug} we have a null LatestRevision");
            }

            return result;
        }

        /// <summary>
        /// Fetches content data location. Will fail if post is missing.
        /// </summary>
        /// <param name="slug">slug (link) of post</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <param name="revision">optional revision number</param>
        /// <returns><see cref="Either"/> <see cref="Failure"/> or the metadata and location</returns>
        public Task<Either<Failure, ContentBlob>> GetObjectLocationForSlug(string slug, ConcurrencyToken cToken,
            CancellationToken token, int revision = 0)
            => GetObjectLocationForContentAsync<Medium, MediaRevision>(ctx.Media, slug, revision, cToken, token);

        /// <summary>
        /// Creates a new media entry in the database. A slug conflict is resolved by a database trigger that
        /// appends a V7 UUID; the resolved slug is read back before returning. Constraint failure errors are
        /// propagated in the return value.
        /// </summary>
        /// <param name="userId">user id of author</param>
        /// <param name="slug">media link slug</param>
        /// <param name="entry">file</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        /// the result of inserting, <see cref="Either"/> <see cref="Failure"/> or inserted slug name
        /// </returns>
        /// <exception cref="InvalidOperationException">
        /// if an internal error occurs during duplicate handling
        /// </exception>
        public async Task<Either<Failure, InsertResult>> CreateNewMediaAsync(Guid userId, string slug, ContentBlob entry,
            CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.media.create", "insert");
            var objectValidity = entry.CheckValidity();
            if (objectValidity is not null)
            {
                operation.SetResult(objectValidity.Value);
                return objectValidity.Value;
            }

            var toInsert = MakeMediaRow(userId, slug);
            var validity = toInsert.CheckValidity();
            if (validity is not null)
            {
                operation.SetResult(validity.Value);
                return validity.Value;
            }
            var revision = entry.ToRevisionRow(userId);
            validity = revision.CheckValidity();
            if (validity is not null)
            {
                operation.SetResult(validity.Value);
                return validity.Value;
            }

            // pre-assign ids so the verify predicate can detect an ambiguous commit
            toInsert.Id = Guid.CreateVersion7();
            revision.Id = Guid.CreateVersion7();
            toInsert.NumberOfRevisions = 1;

            var result = await ctx.CreateContentWithRevisionAsync(ctx.Media, toInsert, revision,
                (asset, rev) =>
                {
                    asset.ContentRevisions.Clear();
                    asset.ContentRevisions.Add(rev);
                }, token);
            operation.SetResult(result);
            return result;
        }


        /// <summary>
        ///     Updates object for medium.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id</param>
        /// <param name="slug">slug name</param>
        /// <param name="contents">new contents</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the <see cref="Failure"/>, if one occurred
        /// </returns>
        public Task<Option<Failure>> UpdateMediaObjectAsync(Guid userId, string slug, ContentBlob contents,
            ConcurrencyToken cToken, CancellationToken token)
        {
            var objectValidity = contents.CheckValidity();
            if (objectValidity is not null)
                return Task.FromResult<Option<Failure>>(objectValidity.Value);

            var revision = contents.ToRevisionRow(userId);
            var validity = revision.CheckValidity();
            if (validity is not null)
                return Task.FromResult<Option<Failure>>(validity.Value!);

            // pre-assign the id so the verify predicate can detect an ambiguous commit
            revision.Id = Guid.CreateVersion7();
            return ctx.UpdateContentRevisionAsync(ctx.Media, ctx.MediaRevisions, slug, revision, cToken,
                (rev, ownerId) => rev.MediaId = ownerId, token);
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
        public Task<Either<Failure, string>> RenameMediaSlugAsync(Guid userId, string oldSlug, string newSlug,
            ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoUpdateSlugAsync(ctx.Media, userId, oldSlug, newSlug,
                cToken, token);

        /// <summary>
        ///     Modifies the permission tags of a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="tags">the new <see cref="PostTags"/> to set</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public Task<Option<Failure>> UpdateMediaTagsAsync(Guid userId, string slug,
            PostTags tags, ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoReplaceTagsAsync("csssg_replace_media_tags", userId, slug, tags, cToken, token);

        /// <summary>
        ///     Modifies the author of a post.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        /// New author is returned on success.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="newUserEmail">email of new author</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the result of changing author,
        ///     <see cref="Either"/> <see cref="Failure"/> or new author's <see cref="Guid"/>
        /// </returns>
        public Task<Either<Failure, Guid>> UpdateMediaAuthorAsync(Guid userId, string slug,
            string newUserEmail, ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoUpdateAuthorAsync(ctx.Media, userId, slug, newUserEmail, cToken, token);

        /// <summary>
        ///     Prunes all non-latest content revisions and tag history for a media entry. Deleted blob locations
        ///     are recorded in the in-flight delete journal for storage garbage collection.
        /// </summary>
        /// <param name="slug">slug of media to prune</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public async Task<Option<Failure>> PruneMediaRevisionsAsync(string slug, ConcurrencyToken cToken,
            CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.media.prune", "delete");
            var result = await SharedContentPrune.PruneContentRevisionsAsync<Medium, MediaRevision>(
                ctx, ctx.Media, slug, cToken,
                async (mediaId, latestRevisionId, ct) =>
                {
                    var locations = await ctx.MediaRevisions.AsNoTracking()
                        .Where(r => r.MediaId == mediaId && r.Id != latestRevisionId)
                        .Select(r => r.Location)
                        .ToListAsync(ct);
                    await ctx.MediaRevisions
                        .Where(r => r.MediaId == mediaId && r.Id != latestRevisionId)
                        .ExecuteDeleteAsync(ct);
                    await ctx.MediaTagHistories
                        .Where(h => h.MediaId == mediaId)
                        .ExecuteDeleteAsync(ct);
                    await ctx.RegisterInflightDeletesAsync(locations, ct);
                    ctx.ChangeTracker.Clear();
                }, token);
            operation.SetResult(result);
            return result;
        }

        /// <summary>
        ///     Deletes a media entry by slug.
        ///     Will fail if slug not found or row state doesn't indicate successful permissions check.
        ///     Returns an enumerable of locations for other layers to delete.
        /// </summary>
        /// <param name="userId">user id of update author</param>
        /// <param name="slug">the slug to update</param>
        /// <param name="cToken">concurrent change detection token</param>
        /// <param name="preflight">
        ///     optional check run after the locations are read but before metadata is deleted.
        ///     Returning a failure aborts the transaction without deleting anything.
        /// </param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise a list of locations to delete</returns>
        public async Task<Either<Failure, IEnumerable<string>>> DeleteMediaAsync(Guid userId, string slug,
            ConcurrencyToken cToken, Func<IEnumerable<string>, Option<Failure>> preflight, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.media.delete", "delete");
            var result = await ctx.DeleteContentWithRevisionsAsync<Medium, MediaRevision>(ctx.Media, slug, cToken,
                id => DeleteRowByIdAsync(ctx, "media", id, token), preflight, token);
            operation.SetResult(result);
            return result;
        }
    }
}
