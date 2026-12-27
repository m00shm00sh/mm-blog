using System.Security.Claims;

using EntityFrameworkCore.Locking;
using LanguageExt;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.Observability;
using CsSsg.Src.Post;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Storage;
using static CsSsg.Src.Post.SharedContent;
using IRevisionWithAuthor = CsSsg.Src.Post.IRevisionWithAuthor;

namespace CsSsg.Src.Static;

internal static class RepositoryConstants
{
    internal const int STATIC_SLUG_MAXLEN = 245;
    internal const int STATIC_CTYPE_MAXLEN = 255;
    internal const int STATIC_LOCATION_MAXLEN = 255;
}

internal static class RepositorySupport
{
    internal static StaticAsset MakeStaticAssetRow(Guid authorId, string slug)
        => new()
        {
            Slug = slug,
            AuthorId = authorId,
            NumberOfRevisions = 1
        };

    extension(Static.Object entry)
    {
        internal StaticRevision ToRevisionRow(Guid authorId)
            => new()
            {
                ContentType = entry.ContentType,
                ContentLength = entry.Size.AssertLength(),
                Location = entry.ContentLocation,
                AuthorId = authorId
            };

        internal Failure? CheckValidity()
            => ValidateStaticFields(entry.Size, entry.ContentType, entry.ContentLocation);
    }

    extension(StaticAsset asset)
    {
        internal Failure? CheckValidity()
        {
            if (string.IsNullOrEmpty(asset.Slug))
                return Failure.Conflict;
            if (asset.Slug.Length > RepositoryConstants.STATIC_SLUG_MAXLEN)
                return Failure.TooLong;
            return null;
        }
    }

    extension(StaticRevision revision)
    {
        internal Failure? CheckValidity()
            => ValidateStaticFields(revision.ContentLength, revision.ContentType, revision.Location);
    }

    extension(long length)
    {
        internal int AssertLength()
        {
            if (length is < 0 or > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(length));
            return (int)length;
        }
    }

    private static Failure? ValidateStaticFields(long size, string contentType, string location)
    {
        if (size < 0)
            return Failure.Conflict;
        if (size > int.MaxValue)
            return Failure.TooLong;
        if (string.IsNullOrWhiteSpace(contentType))
            return Failure.Conflict;
        if (contentType.Length > RepositoryConstants.STATIC_CTYPE_MAXLEN)
            return Failure.TooLong;
        if (string.IsNullOrWhiteSpace(location))
            return Failure.Conflict;
        if (location.Length > RepositoryConstants.STATIC_LOCATION_MAXLEN)
            return Failure.TooLong;
        return null;
    }
}

internal static partial class RepositoryExtensions
{
    extension(AppDbContext ctx)
    {
        public async Task<(Entry, ConcurrencyToken)?> GetMetadataForStaticAsync(string slug, CancellationToken token,
            bool resolveAuthor = true, bool expandRevisions = false)
        {
            IReadOnlyList<IRevisionWithAuthor> emptyRevisions = [];

            IQueryable<StaticAsset> query = ctx.StaticAssets.AsNoTracking()
                .Where(a => a.Slug == slug)
                .Include(a => a.LatestContentRevision);
            if (resolveAuthor)
                query = query.Include(a => a.Author);
            if (expandRevisions)
                query = query
                    .Include(a => a.ContentRevisions)
                    .ThenInclude(r => r.Author);

            var row = await query.Select(a => new
                {
                    a.AuthorId,
                    AuthorHandle = resolveAuthor ? a.Author.Email : null!,
                    ContentType = a.LatestContentRevision != null ? a.LatestContentRevision.ContentType : null!,
                    Size = a.LatestContentRevision != null ? (long?)a.LatestContentRevision.ContentLength : null,
                    a.UpdatedAt,
                    ContentRevisions = expandRevisions
                        ? a.ContentRevisions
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
                AuthorHandle: row.AuthorHandle,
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
                .Include(a => a.Author)
                .Include(a => a.LatestContentRevision)
                .Where(a => a.LatestContentRevisionId != null)
                .Where(a => a.UpdatedAt < DateTime.SpecifyKind(beforeOrAt.UtcDateTime, DateTimeKind.Unspecified))
                .OrderByDescending(a => a.UpdatedAt)
                .Take(limit);

            return await query.Select(a => new Entry(
                    a.Slug,
                    a.LatestContentRevision!.ContentType,
                    a.LatestContentRevision.ContentLength,
                    a.Author.Email,
                    a.UpdatedAt,
                    a.NumberOfRevisions,
                    System.Array.Empty<IRevisionWithAuthor>()))
                .ToListAsync(token);
        }

        public async Task<Either<Failure, Static.Object>> GetObjectLocationForSlugAsync(string slug,
            CancellationToken token, int revision = 0)
        {
            if (revision < 0)
                return Failure.NotFound;

            var row = await ctx.StaticAssets.AsNoTracking()
                .Where(a => a.Slug == slug)
                .Select(a => new
                {
                    Revision = a.ContentRevisions
                        .Where(r => revision > 0
                            ? r.RevisionNumber == revision
                            : r.Id == a.LatestContentRevisionId)
                        .Select(r => new
                        {
                            r.ContentType,
                            r.ContentLength,
                            r.UpdatedAt,
                            r.Location
                        })
                        .FirstOrDefault()
                })
                .SingleOrDefaultAsync(token);
            if (row is null)
                return Failure.NotFound;
            if (row.Revision is null)
                return Failure.NotFound;
            return new Static.Object(row.Revision.ContentType, row.Revision.Location,
                row.Revision.ContentLength, row.Revision.UpdatedAt);
        }

        public async Task<Either<Failure, InsertResult>> CreateNewStaticAsync(Guid userId, string slug,
            Static.Object entry, CancellationToken token)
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
            revision.AssetId = toInsert.Id;

            var didResolveDuplicate = false;
            var insertResult = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                ctx.ChangeTracker.Clear();
                toInsert.ContentRevisions.Clear();
                toInsert.ContentRevisions.Add(revision);

                didResolveDuplicate = await DoCreateSlugInsideTransactionAsync(toInsert,
                    (row, ct) => TryInsertWithSlugReadbackAsync(ctx, ctx.StaticAssets, row, ct), token);

                ctx.ChangeTracker.Clear();
                await ctx.RemoveInflightBlobsAsync([revision.Location], token);
            },
            async ct => await ctx.StaticAssets.AsNoTracking().AnyAsync(a => a.Id == toInsert.Id, ct),
            token);
            var result = insertResult.ToEither(new InsertResult(toInsert.Slug, didResolveDuplicate)).Swap();
            operation.SetResult(result);
            return result;
        }

        public async Task<Option<Failure>> UpdateStaticObjectAsync(Guid userId, string slug,
            Static.Object contents, ConcurrencyToken cToken, CancellationToken token)
        {
            var objectValidity = contents.CheckValidity();
            if (objectValidity is not null)
                return objectValidity.Value;

            var revision = contents.ToRevisionRow(userId);
            var validity = revision.CheckValidity();
            if (validity is not null)
                return validity.Value;

            revision.Id = Guid.CreateVersion7();
            Guid assetId = default;

            return await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                ctx.ChangeTracker.Clear();
                var row = await RequireForUpdateAsync(ctx, ctx.StaticAssets, slug, cToken, token);

                assetId = row.Id;
                revision.AssetId = row.Id;
                ctx.StaticRevisions.Add(revision);
                await ctx.SaveChangesAsync(token);

                ctx.ChangeTracker.Clear();
                await ctx.RemoveInflightBlobsAsync([revision.Location], token);
            },
            async ct => assetId != default && await ctx.StaticAssets.AsNoTracking()
                .AnyAsync(a => a.Id == assetId && a.LatestContentRevisionId == revision.Id, ct),
            token);
        }

        public Task<Either<Failure, string>> RenameStaticSlugAsync(Guid userId, string oldSlug, string newSlug,
            ConcurrencyToken cToken, CancellationToken token)
            => ctx.DoUpdateSlugAsync(ctx.StaticAssets, userId, oldSlug, newSlug, cToken, token);

        public async Task<Either<Failure, IEnumerable<string>>> DeleteStaticAsync(Guid userId, string slug,
            ConcurrencyToken cToken, Func<IEnumerable<string>, Option<Failure>> preflight, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.static.delete", "delete");
            IEnumerable<string> locations = null!;
            var failure = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                var row = await ctx.StaticAssets
                    .AsNoTracking()
                    .Where(a => a.Slug == slug)
                    .ForUpdate()
                    .Include(a => a.ContentRevisions)
                    .Select(a => new
                    {
                        a.Id,
                        a.PVer,
                        Locations = a.ContentRevisions.Select(r => r.Location).ToList()
                    })
                    .SingleOrDefaultAsync(token);

                if (row is null)
                    throw new FailureException(Failure.NotFound);
                if (row.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);

                locations = row.Locations;
                preflight(locations).IfSome(f => throw new FailureException(f));

                await ctx.Database.ExecuteSqlAsync($"DELETE FROM static_assets WHERE id={row.Id}", token);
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
