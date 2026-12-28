using LanguageExt;
using EntityFrameworkCore.Locking;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Storage;
using static CsSsg.Src.Post.SharedContent;

namespace CsSsg.Src.Post;

internal static partial class SharedContentFiles
{
    extension(AppDbContext ctx)
    {
        internal async Task<Either<Failure, ContentBlob>> GetObjectLocationForContentAsync<TAsset, TRevision>(
            DbSet<TAsset> table, string slug, int revision, ConcurrencyToken? expectedToken,
            CancellationToken token)
            where TAsset : class, IHasAuthorAndSlug, IHasPermissionsVersion, IHasRevision<TRevision>
            where TRevision : class, IStoredContentRevision
        {
            if (revision < 0)
                return Failure.NotFound;
            var row = await table.AsNoTracking()
                .Where(a => a.Slug == slug)
                .Select(a => new
                {
                    a.PVer,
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
            if (row?.Revision is null)
                return Failure.NotFound;
            if (expectedToken is { } cToken && row.PVer != cToken.Value)
                return Failure.Conflict;
            return new ContentBlob(row.Revision.ContentType, row.Revision.Location,
                row.Revision.ContentLength, row.Revision.UpdatedAt);
        }

        internal async Task<Either<Failure, InsertResult>> CreateContentWithRevisionAsync<TAsset, TRevision>(
            DbSet<TAsset> table, TAsset toInsert, TRevision revision, Action<TAsset, TRevision> link,
            CancellationToken token)
            where TAsset : class, IIdTable, IHasAuthorAndSlug, IHasRevision<TRevision>
            where TRevision : class, IStoredContentRevision
        {
            var didResolveDuplicate = false;
            var insertResult = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                ctx.ChangeTracker.Clear();
                link(toInsert, revision);
                didResolveDuplicate = await DoCreateSlugInsideTransactionAsync(toInsert,
                    (row, ct) => TryInsertWithSlugReadbackAsync(ctx, table, row, ct), token);
                ctx.ChangeTracker.Clear();
                await ctx.RemoveInflightBlobsAsync([revision.Location], token);
            },
            async ct => await table.AsNoTracking().AnyAsync(a => a.Id == toInsert.Id, ct),
            token);
            return insertResult.ToEither(new InsertResult(toInsert.Slug, didResolveDuplicate)).Swap();
        }

        internal async Task<Option<Failure>> UpdateContentRevisionAsync<TAsset, TRevision>(
            DbSet<TAsset> table, DbSet<TRevision> revisions, string slug, TRevision revision,
            ConcurrencyToken cToken, Action<TRevision, Guid> setOwner, CancellationToken token)
            where TAsset : class, IIdTable, IHasAuthorAndSlug, IHasPermissionsVersion, IHasRevision<TRevision>
            where TRevision : class, IStoredContentRevision
        {
            var ownerId = Guid.Empty;
            return await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                ctx.ChangeTracker.Clear();
                var row = await RequireForUpdateAsync(ctx, table, slug, cToken, token);
                ownerId = row.Id;
                setOwner(revision, row.Id);
                revisions.Add(revision);
                await ctx.SaveChangesAsync(token);
                ctx.ChangeTracker.Clear();
                await ctx.RemoveInflightBlobsAsync([revision.Location], token);
            },
            async ct => ownerId != Guid.Empty && await table.AsNoTracking()
                .AnyAsync(a => a.Id == ownerId && a.LatestContentRevisionId == revision.Id, ct),
            token);
        }

        internal async Task<Either<Failure, IEnumerable<string>>> DeleteContentWithRevisionsAsync<TAsset, TRevision>(
            DbSet<TAsset> table, string slug, ConcurrencyToken cToken, Func<Guid, Task> deleteById,
            Func<IEnumerable<string>, Option<Failure>> preflight, CancellationToken token)
            where TAsset : class, IIdTable, IHasAuthorAndSlug, IHasPermissionsVersion, IHasRevision<TRevision>
            where TRevision : class, IStoredContentRevision
        {
            IEnumerable<string> locations = null!;
            var failure = await ctx.ExecuteFailableTransactionAsync(async _ =>
            {
                var row = await table
                    .AsNoTracking()
                    .Where(a => a.Slug == slug)
                    .ForUpdate()
                    .Include(a => a.ContentRevisions)
                    .Select(a => new { a.Id, a.PVer, Locations = a.ContentRevisions.Select(r => r.Location).ToList() })
                    .SingleOrDefaultAsync(token);
                if (row is null)
                    throw new FailureException(Failure.NotFound);
                if (row.PVer != cToken.Value)
                    throw new FailureException(Failure.Conflict);
                locations = row.Locations;
                preflight(locations).IfSome(f => throw new FailureException(f));
                await deleteById(row.Id);
                await ctx.RegisterInflightDeletesAsync(locations, token);
            }, token);
            if (failure.IsNone && locations is null)
                throw new InvalidOperationException("no failure was detected but no locations were found");
            return failure.ToEither(locations).Swap();
        }
    }

    internal static Task DeleteRowByIdAsync<TAsset>(AppDbContext ctx, string tableName, Guid id,
        CancellationToken token)
        where TAsset : class, IIdTable
    {
        // tableName is an internal constant supplied by a repository wrapper, never user input.
        return ctx.Database.ExecuteSqlRawAsync($"DELETE FROM {tableName} WHERE id = {{0}}", [id], token);
    }
}
