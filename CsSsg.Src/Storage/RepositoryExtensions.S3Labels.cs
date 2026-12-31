using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;

namespace CsSsg.Src.Storage;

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
        /// <remarks>
        /// Uses one atomic insert with <c>ON CONFLICT DO NOTHING</c>. Letting the unique constraint raise and
        /// catching it in EF would still cause EF Core to log a command error before the exception is caught.
        /// </remarks>
        internal Task<int> InsertS3LabelIfMissingAsync(S3Label label, CancellationToken token)
            => ctx.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 INSERT INTO s3_labels (label, region, bucket, service_url, prefix)
                 VALUES ({label.Label}, {label.Region}, {label.Bucket}, {label.ServiceUrl}, {label.Prefix})
                 ON CONFLICT (label) DO NOTHING
                 """, token);
    }
}
