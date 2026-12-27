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
                    m.UpdatedAt,
                    Tags = m.Tags.Select(t => t.Tag).ToList(),
                    ContentRevisions = expandRevisions
                        ? m.ContentRevisions
                            .OrderByDescending(r => r.RevisionNumber)
                            .Select(r => new Revision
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
        public async Task<Either<Failure, Object>> GetObjectLocationForSlug(string slug, ConcurrencyToken cToken,
            CancellationToken token, int revision = 0)
        {
            if (revision < 0)
                return Failure.NotFound;
            var query = ctx.Media.AsNoTracking()
                .Where(m => m.Slug == slug)
                .Include(p => p.ContentRevisions);

            var row = await query.Select(m => new
                {
                    Revision = m.ContentRevisions
                        .Where(r =>
                            revision > 0
                                ? r.RevisionNumber == revision
                                : r.Id == m.LatestContentRevisionId
                        )
                        .Select(r => new
                        {
                            r.Id,
                            r.ContentType,
                            r.ContentLength,
                            r.UpdatedAt,
                            r.Location
                        }).FirstOrDefault(),
                    m.AuthorId,
                    ConcurrencyToken = new ConcurrencyToken(m.PVer)
                })
                .SingleOrDefaultAsync(token);
            if (row is null)
                return Failure.NotFound;
            if (row.ConcurrencyToken != cToken)
                return Failure.Conflict;

            if (row.Revision == null)
            {
                if (revision > 0)
                    return Failure.NotFound;
                throw new InvalidOperationException($"for slug {slug} we have a null LatestRevision");
            }

            var contentType = row.Revision.ContentType;
            var length = row.Revision.ContentLength;
            var location = row.Revision.Location;
            return new Object(contentType, location, length, row.Revision.UpdatedAt);
        }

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
        public async Task<Either<Failure, InsertResult>> CreateNewMediaAsync(Guid userId, string slug, Object entry,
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

            var didResolveDuplicate = false;

            var insertResult = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                // a retry must start from a clean tracker so the media and revision are inserted exactly once
                ctx.ChangeTracker.Clear();
                toInsert.ContentRevisions.Clear();
                toInsert.ContentRevisions.Add(revision);

                didResolveDuplicate = await DoCreateSlugInsideTransactionAsync(toInsert,
                    ctx.TryToInsertMediaRowAsync, token);

                // the revision insert trigger points the medium at this revision and updates num_revs
                ctx.ChangeTracker.Clear();

                // the metadata commit and journal completion are one transaction, so a crash cannot leave a
                // committed save looking like an abandoned write
                await ctx.RemoveInflightBlobsAsync([revision.Location], token);
            },
            async ct => await ctx.Media.AsNoTracking()
                .AnyAsync(m => m.Id == toInsert.Id, ct),
            token);
            var result = insertResult.ToEither(new InsertResult(toInsert.Slug, didResolveDuplicate)).Swap();
            operation.SetResult(result);
            return result;
        }


        /// <summary>
        /// Tries to insert a Medium (with cancellation).
        /// </summary>
        /// <param name="row">the medium to insert</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred; otherwise <c>None</c> with the slug resolved</returns>
        private Task<Option<Failure>> TryToInsertMediaRowAsync(Medium row, CancellationToken token)
            => SharedContent.TryInsertWithSlugReadbackAsync(ctx, ctx.Media, row, token);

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
        public Task<Option<Failure>> UpdateMediaObjectAsync(Guid userId, string slug, Object contents,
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
            Guid mediaId = default;

            return ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                // a retry must start from a clean tracker so the revision is inserted exactly once
                ctx.ChangeTracker.Clear();
                var row = await SharedContent.RequireForUpdateAsync(ctx, ctx.Media, slug, cToken, token);

                mediaId = row.Id;
                revision.MediaId = row.Id;
                // explicitly Add so EF treats the pre-assigned key as a new row rather than an update
                ctx.MediaRevisions.Add(revision);
                await ctx.SaveChangesAsync(token);

                // the revision insert trigger updates the medium's latest-revision pointer and num_revs
                ctx.ChangeTracker.Clear();

                // clear the in-flight marker in the same transaction as the revision it confirms
                await ctx.RemoveInflightBlobsAsync([revision.Location], token);
            },
            async ct => mediaId != default && await ctx.Media.AsNoTracking()
                .AnyAsync(m => m.Id == mediaId && m.LatestContentRevisionId == revision.Id, ct),
            token);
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
            IEnumerable<string> locations = null!;
            var failure = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                // fetch the row and optimistic concurrency tokens only; we will use raw sql for the delete because
                // EF's change tracker doesn't like the weak circular reference and this will avoid an unnecessary
                // UPDATE whose only role is to set a FK ID to NULL to kill a dependency
                var row = await ctx.Media
                    .AsNoTracking()
                    .Where(p => p.Slug == slug)
                    .ForUpdate()
                    .Include(p => p.ContentRevisions)
                    .Select(p => new
                    {
                        p.Id,
                        p.PVer,
                        Locations = p.ContentRevisions.Select(r => r.Location).ToList()
                    })
                    .SingleOrDefaultAsync(token);

                if (row is null)
                    throw new FailureException(Failure.NotFound);
                if (row.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                locations = row.Locations;
                preflight(locations).IfSome(f => throw new FailureException(f));

                await ctx.Database.ExecuteSqlAsync($"DELETE FROM media WHERE id={row.Id}", token);

                // record the blobs that still need deleting in the same transaction that removed their
                // references; a crash between here and the handler delete leaves rows the collector retries
                await ctx.RegisterInflightDeletesAsync(locations, token);
            }, token);
            if (failure.IsNone && locations is null)
                throw new InvalidOperationException("no failure was detected but no locations were found");
            var result = failure.ToEither(locations).Swap();
            operation.SetResult(result);
            return result;
        }
    }
}
