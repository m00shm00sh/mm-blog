using LanguageExt;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.Observability;
using CsSsg.Src.Post;
using CsSsg.Src.SharedTypes;
using static CsSsg.Src.Post.SharedContent;
using static CsSsg.Src.Post.SharedContentFiles;
using IRevisionWithAuthor = CsSsg.Src.Post.IRevisionWithAuthor;

namespace CsSsg.Src.Static;

internal static class RepositorySupport
{
    internal static StaticAsset MakeStaticAssetRow(Guid authorId, string slug)
        => new()
        {
            Slug = slug,
            AuthorId = authorId,
            NumberOfRevisions = 1
        };

    extension(ContentBlob entry)
    {
        internal StaticRevision ToRevisionRow(Guid authorId)
            => new()
            {
                ContentType = entry.ContentType,
                ContentLength = entry.Size.AssertContentLength(),
                Location = entry.ContentLocation,
                AuthorId = authorId
            };

        internal Failure? CheckValidity()
            => ContentBlobSupport.Validate(entry.Size, entry.ContentType, entry.ContentLocation);
    }

    extension(StaticAsset asset)
    {
        internal Failure? CheckValidity()
        {
            if (string.IsNullOrEmpty(asset.Slug))
                return Failure.Conflict;
            if (asset.Slug.Length > ContentBlobSupport.SLUG_MAXLEN)
                return Failure.TooLong;
            return null;
        }
    }

    extension(StaticRevision revision)
    {
        internal Failure? CheckValidity()
            => ContentBlobSupport.Validate(revision.ContentLength, revision.ContentType, revision.Location);
    }

}

internal static class RepositoryExtensions
{
    extension(AppDbContext ctx)
    {
        public async Task<(Entry, ConcurrencyToken)?> GetMetadataForStaticAsync(string slug, CancellationToken token,
            bool expandRevisions = false)
        {
            IReadOnlyList<IRevisionWithAuthor> emptyRevisions = [];

            IQueryable<StaticAsset> query = ctx.StaticAssets.AsNoTracking()
                .Where(a => a.Slug == slug)
                .Include(a => a.LatestContentRevision);
            if (expandRevisions)
                query = query
                    .Include(a => a.ContentRevisions)
                    .ThenInclude(r => r.Author);

            var row = await query.Select(a => new
                {
                    ContentType = a.LatestContentRevision != null ? a.LatestContentRevision.ContentType : null!,
                    Size = a.LatestContentRevision != null ? (long?)a.LatestContentRevision.ContentLength : null,
                    a.UpdatedAt,
                    ContentRevisions = expandRevisions
                        ? a.ContentRevisions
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
                    ConcurrencyToken = new ConcurrencyToken(a.PVer)
                })
                .SingleOrDefaultAsync(cancellationToken: token);
            if (row is null)
                return null;

            if (row.ContentType == null || row.Size == null)
                throw new InvalidOperationException($"latest revision is null for static slug {slug}");

            var entry = new Entry(
                Slug: slug,
                ContentType: row.ContentType,
                Size: row.Size.Value,
                LastModified: row.UpdatedAt,
                RevisionCount: expandRevisions ? row.ContentRevisions.Count() : 0,
                Revisions: row.ContentRevisions);
            return (entry, row.ConcurrencyToken);
        }

        public Task<Option<DateTimeOffset>> GetModifyTimeForStaticAsync(string slug, CancellationToken token)
            => GetModifyTimeAsync(ctx, ctx.StaticAssets, slug, token);

        public async Task<List<Entry>> GetAllStaticEntriesAsync(DateTimeOffset beforeOrAt, int limit,
            CancellationToken token)
        {
            var query = ctx.StaticAssets.AsNoTracking()
                .Include(a => a.LatestContentRevision)
                .Where(a => a.LatestContentRevisionId != null)
                .Where(a => a.UpdatedAt < DateTime.SpecifyKind(beforeOrAt.UtcDateTime, DateTimeKind.Unspecified))
                .OrderByDescending(a => a.UpdatedAt)
                .Take(limit);

            return await query.Select(a => new Entry(
                    a.Slug,
                    a.LatestContentRevision!.ContentType,
                    a.LatestContentRevision.ContentLength,
                    a.UpdatedAt,
                    a.NumberOfRevisions,
                    Array.Empty<IRevisionWithAuthor>()))
                .ToListAsync(token);
        }

        public Task<Either<Failure, ContentBlob>> GetObjectLocationForSlugAsync(string slug,
            CancellationToken token, int revision = 0)
            => ctx.GetObjectLocationForContentAsync<StaticAsset, StaticRevision>(ctx.StaticAssets, slug, revision,
                null, token);

        public async Task<Either<Failure, InsertResult>> CreateNewStaticAsync(Guid userId, string slug,
            ContentBlob entry, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.static.create", "insert");
            var objectValidity = entry.CheckValidity();
            if (objectValidity is not null)
            {
                operation.SetResult(objectValidity.Value);
                return objectValidity.Value;
            }

            var toInsert = RepositorySupport.MakeStaticAssetRow(userId, slug);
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

            toInsert.Id = Guid.CreateVersion7();
            revision.Id = Guid.CreateVersion7();
            var result = await ctx.CreateContentWithRevisionAsync(ctx.StaticAssets, toInsert, revision,
                (asset, rev) =>
                {
                    rev.AssetId = asset.Id;
                    asset.ContentRevisions.Clear();
                    asset.ContentRevisions.Add(rev);
                }, token);
            operation.SetResult(result);
            return result;
        }

        public async Task<Option<Failure>> UpdateStaticObjectAsync(Guid userId, string slug,
            ContentBlob contents, ConcurrencyToken cToken, CancellationToken token)
        {
            var objectValidity = contents.CheckValidity();
            if (objectValidity is not null)
                return objectValidity.Value;

            var revision = contents.ToRevisionRow(userId);
            var validity = revision.CheckValidity();
            if (validity is not null)
                return validity.Value;

            revision.Id = Guid.CreateVersion7();
            return await ctx.UpdateContentRevisionAsync(ctx.StaticAssets, ctx.StaticRevisions, slug, revision, cToken,
                (rev, ownerId) => rev.AssetId = ownerId, token);
        }

        public Task<Either<Failure, string>> RenameStaticSlugAsync(Guid userId, string oldSlug, string newSlug,
            ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoUpdateSlugAsync(ctx.StaticAssets, userId, oldSlug, newSlug, cToken, token);

        public async Task<Either<Failure, IEnumerable<string>>> DeleteStaticAsync(string slug,
            ConcurrencyToken cToken, Func<IEnumerable<string>, Option<Failure>> preflight, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.static.delete", "delete");
            var result = await ctx.DeleteContentWithRevisionsAsync<StaticAsset, StaticRevision>(ctx.StaticAssets, slug, cToken,
                id => DeleteRowByIdAsync<StaticAsset>(ctx, "static_assets", id, token), preflight, token);
            operation.SetResult(result);
            return result;
        }
    }
}
