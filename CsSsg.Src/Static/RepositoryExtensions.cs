using LanguageExt;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.Observability;
using CsSsg.Src.Post;
using CsSsg.Src.Storage;
using CsSsg.Src.SharedTypes;
using static CsSsg.Src.Post.SharedContent;
using static CsSsg.Src.Post.SharedContentFiles;
using IRevisionWithAuthor = CsSsg.Src.Post.IRevisionWithAuthor;

namespace CsSsg.Src.Static;

internal static class RepositorySupport
{
    internal static async Task AcquireSlugLocksAsync(AppDbContext ctx, IEnumerable<string> slugs,
        CancellationToken token)
    {
        foreach (var slug in slugs.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var key = "static_asset:" + slug;
            await ctx.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", token);
        }
    }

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
                    a.NumberOfRevisions,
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
                RevisionCount: row.NumberOfRevisions,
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
            => GetObjectLocationForContentAsync<StaticAsset, StaticRevision>(ctx.StaticAssets, slug, revision,
                null, token);

        public async Task<Either<Failure, StaticUploadResult>> UpsertStaticAsync(Guid userId, string slug,
            ContentBlob entry, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.static.upsert", "upsert");
            var objectValidity = entry.CheckValidity();
            if (objectValidity is not null)
            {
                operation.SetResult(objectValidity.Value);
                return objectValidity.Value;
            }

            var candidate = RepositorySupport.MakeStaticAssetRow(userId, slug);
            var validity = candidate.CheckValidity();
            if (validity is not null)
            {
                operation.SetResult(validity.Value);
                return validity.Value;
            }

            var revisionTemplate = entry.ToRevisionRow(userId);
            validity = revisionTemplate.CheckValidity();
            if (validity is not null)
            {
                operation.SetResult(validity.Value);
                return validity.Value;
            }

            var result = default(StaticUploadResult);
            var failure = await ctx.ExecuteFailableTransactionAsync(async ct =>
            {
                ctx.ChangeTracker.Clear();
                // Read existence before waiting on the slug lock. If the target appears while we wait for a
                // concurrent rename/upsert, this operation is the later concurrent writer and must conflict.
                var existedBeforeLock = await ctx.StaticAssets.AsNoTracking()
                    .AnyAsync(a => a.Slug == slug, ct);
                await RepositorySupport.AcquireSlugLocksAsync(ctx, [slug], ct);
                ctx.ChangeTracker.Clear();
                var existingId = await ctx.StaticAssets.AsNoTracking()
                    .Where(a => a.Slug == slug)
                    .Select(a => (Guid?)a.Id)
                    .SingleOrDefaultAsync(ct);
                if (existedBeforeLock != existingId.HasValue)
                    throw new FailureException(Failure.Conflict);

                var revision = entry.ToRevisionRow(userId);
                revision.Id = Guid.CreateVersion7();
                if (existingId is null)
                {
                    var toAdd = RepositorySupport.MakeStaticAssetRow(userId, slug);
                    toAdd.Id = Guid.CreateVersion7();
                    revision.AssetId = toAdd.Id;
                    toAdd.ContentRevisions.Add(revision);
                    ctx.StaticAssets.Add(toAdd);
                    result = new StaticUploadResult(slug, true);
                }
                else
                {
                    revision.AssetId = existingId.Value;
                    ctx.StaticRevisions.Add(revision);
                    result = new StaticUploadResult(slug, false);
                }

                if ((await ctx.TryToCommitChangesAsync(ct)).ToNullable() is { } saveFailure)
                    throw new FailureException(saveFailure);
                ctx.ChangeTracker.Clear();
                await ctx.RemoveInflightBlobsAsync([entry.ContentLocation], ct);
            }, token);
            if (failure.IsSome)
            {
                var code = failure.Match(f => f, () => default);
                operation.SetResult(code);
                return code;
            }

            operation.SetResult("success");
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

        public async Task<Either<Failure, string>> RenameStaticSlugAsync(Guid userId, string oldSlug, string newSlug,
            CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.static.rename", "update");
            var candidate = RepositorySupport.MakeStaticAssetRow(userId, newSlug);
            var validity = candidate.CheckValidity();
            if (validity is not null)
            {
                operation.SetResult(validity.Value);
                return validity.Value;
            }

            if (oldSlug == newSlug)
            {
                var exists = await ctx.StaticAssets.AsNoTracking().AnyAsync(a => a.Slug == oldSlug, token);
                if (!exists)
                {
                    operation.SetResult(Failure.NotFound);
                    return Failure.NotFound;
                }

                operation.SetResult("success");
                return newSlug;
            }

            var failure = await ctx.ExecuteFailableTransactionAsync(async ct =>
            {
                ctx.ChangeTracker.Clear();
                // Snapshot source existence before waiting on the shared slug locks so a concurrent rename
                // that moved the source first is reported as a conflict rather than a misleading 404.
                var sourceExistedBeforeLock = await ctx.StaticAssets.AsNoTracking()
                    .AnyAsync(a => a.Slug == oldSlug, ct);
                await RepositorySupport.AcquireSlugLocksAsync(ctx, [oldSlug, newSlug], ct);
                ctx.ChangeTracker.Clear();
                var source = await ctx.StaticAssets.SingleOrDefaultAsync(a => a.Slug == oldSlug, ct);
                if (source is null)
                    throw new FailureException(
                        sourceExistedBeforeLock ? Failure.Conflict : Failure.NotFound);
                var targetExists = await ctx.StaticAssets.AsNoTracking().AnyAsync(a => a.Slug == newSlug, ct);
                if (targetExists)
                    throw new FailureException(Failure.Conflict);
                source.Slug = newSlug;
                if ((await ctx.TryToCommitChangesAsync(ct)).ToNullable() is { } saveFailure)
                    throw new FailureException(saveFailure);
                ctx.ChangeTracker.Clear();
            }, token);
            if (failure.IsSome)
            {
                var code = failure.Match(f => f, () => default);
                operation.SetResult(code);
                return code;
            }

            operation.SetResult("success");
            return newSlug;
        }

        public async Task<Option<Failure>> PruneStaticRevisionsAsync(string slug, ConcurrencyToken cToken,
            CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.static.prune", "delete");
            var result = await SharedContentPrune.PruneContentRevisionsAsync<StaticAsset, StaticRevision>(
                ctx, ctx.StaticAssets, slug, cToken,
                async (assetId, latestRevisionId, ct) =>
                {
                    var locations = await ctx.StaticRevisions.AsNoTracking()
                        .Where(r => r.AssetId == assetId && r.Id != latestRevisionId)
                        .Select(r => r.Location)
                        .ToListAsync(ct);
                    await ctx.StaticRevisions
                        .Where(r => r.AssetId == assetId && r.Id != latestRevisionId)
                        .ExecuteDeleteAsync(ct);
                    await ctx.RegisterInflightDeletesAsync(locations, ct);
                    ctx.ChangeTracker.Clear();
                }, token);
            operation.SetResult(result);
            return result;
        }

        public async Task<Either<Failure, IEnumerable<string>>> DeleteStaticAsync(string slug,
            ConcurrencyToken cToken, Func<IEnumerable<string>, Option<Failure>> preflight, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.static.delete", "delete");
            var result = await ctx.DeleteContentWithRevisionsAsync<StaticAsset, StaticRevision>(ctx.StaticAssets, slug, cToken,
                id => DeleteRowByIdAsync(ctx, "static_assets", id, token), preflight, token);
            operation.SetResult(result);
            return result;
        }
    }
}
