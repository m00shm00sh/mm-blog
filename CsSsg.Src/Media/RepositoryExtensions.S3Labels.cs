using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Media;

internal static partial class RepositoryExtensions
{
    extension(AppDbContext ctx)
    {
        /// <summary>
        /// Finds the durable locator metadata for an S3 instance label.
        /// </summary>
        internal Task<S3Label?> FindS3LabelAsync(string label, CancellationToken token)
            => ctx.S3Labels.AsNoTracking().SingleOrDefaultAsync(l => l.Label == label, token);

        /// <summary>
        /// Lists every durable S3 instance label locator.
        /// </summary>
        internal Task<List<S3Label>> ListS3LabelsAsync(CancellationToken token)
            => ctx.S3Labels.AsNoTracking().OrderBy(l => l.Label).ToListAsync(token);

        /// <summary>
        /// Inserts the non-sensitive locator metadata for an S3 instance label if it does not already exist.
        /// Labels are immutable: an existing row is left untouched.
        /// </summary>
        internal async Task InsertS3LabelIfMissingAsync(S3Label label, CancellationToken token)
        {
            // Avoid a self-conflict when the row is already tracked by this context, and skip an extra insert for
            // the common already-persisted case. A concurrent insert still races down to the unique conflict.
            if (ctx.S3Labels.Local.Any(l => l.Label == label.Label)
                || await ctx.S3Labels.AsNoTracking().AnyAsync(l => l.Label == label.Label, token))
                return;

            await ctx.S3Labels.AddAsync(label, token);
            var failure = await ctx.TryToCommitChangesAsync(token);
            if (failure.IsNone)
                return;

            // A duplicate label is an expected no-op. Detach the failed insert so the context remains usable for
            // the rest of the request; other DB failures still propagate.
            var entry = ctx.Entry(label);
            if (entry.State != EntityState.Detached)
                entry.State = EntityState.Detached;
            if (failure.ToNullable() is { } code && code != Failure.Conflict)
                throw new InvalidOperationException($"failed to insert S3 label '{label.Label}': {code}");
        }
    }
}
