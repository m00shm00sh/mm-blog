using EntityFrameworkCore.Locking;
using LanguageExt;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Post;

/// <summary>
/// Shared transaction wrapper for pruning content revision history across posts, media, and static assets.
/// </summary>
internal static class SharedContentPrune
{
    internal static async Task<Option<Failure>> PruneContentRevisionsAsync<TAsset, TRevision>(
        AppDbContext ctx, DbSet<TAsset> table, string slug, SharedContent.ConcurrencyToken cToken,
        Func<Guid, Guid, CancellationToken, Task> prune, CancellationToken token)
        where TAsset : class, IIdTable, IHasAuthorAndSlug, IHasPermissionsVersion, IHasRevision<TRevision>
        where TRevision : class, Db.IRevision
    {
        return await ctx.ExecuteFailableTransactionAsync(async ct =>
        {
            var row = await table.AsNoTracking()
                .Where(item => item.Slug == slug)
                .ForUpdate()
                .Select(item => new { item.Id, item.PVer, item.LatestContentRevisionId })
                .SingleOrDefaultAsync(ct);
            if (row is null)
                throw new FailureException(Failure.NotFound);
            if (row.PVer != cToken.Value)
                throw new FailureException(Failure.Conflict);
            if (row.LatestContentRevisionId is null)
                throw new InvalidOperationException(
                    $"latest revision is null for {typeof(TAsset).Name} slug {slug}");
            await prune(row.Id, row.LatestContentRevisionId.Value, ct);
        }, token);
    }
}
