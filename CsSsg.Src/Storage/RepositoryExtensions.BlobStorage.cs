using System.Data;
using System.Runtime.CompilerServices;

using LanguageExt;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Storage;
using static RepositoryConstants;
using static RepositorySupport;

internal static partial class RepositoryExtensions
{
    extension(AppDbContext ctx)
    {
        /// <summary>
        /// Returns which of the supplied locations are still referenced by media or static revisions.
        /// </summary>
        /// <remarks>
        /// Only the caller's candidate set is queried, in bounded chunks, so the cleaner does not need to load
        /// every referenced location or issue a storage-specific anti-join.
        /// </remarks>
        /// <param name="locations">candidate blob locations</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the subset of <paramref name="locations"/> that revisions still reference</returns>
        internal async Task<System.Collections.Generic.HashSet<string>> ListReferencedLocationsAsync(
            IReadOnlyCollection<string> locations, CancellationToken token)
        {
            var referenced = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            foreach (var chunk in locations.Chunk(REFERENCED_LOCATION_CHUNK_SIZE))
            {
                var media = await ctx.MediaRevisions
                    .AsNoTracking()
                    .Where(r => chunk.Contains(r.Location))
                    .Select(r => r.Location)
                    .Distinct()
                    .ToListAsync(token);
                var staticAssets = await ctx.StaticRevisions
                    .AsNoTracking()
                    .Where(r => chunk.Contains(r.Location))
                    .Select(r => r.Location)
                    .Distinct()
                    .ToListAsync(token);
                referenced.UnionWith(media);
                referenced.UnionWith(staticAssets);
            }
            return referenced;
        }

        /// <summary>
        /// Lists the ids of the stored media blobs.
        /// </summary>
        /// <param name="createdBefore">when supplied, only blobs created before this instant are listed</param>
        /// <param name="token">async cancellation token</param>
        internal async IAsyncEnumerable<Guid> ListAllMediaBlobsAsync(DateTime? createdBefore,
            [EnumeratorCancellation] CancellationToken token)
        {
            var query = ctx.MediaBlobs.AsNoTracking();
            if (createdBefore is { } cutoff)
            {
                // created_at is timestamp without time zone, so Npgsql rejects a Kind=Utc parameter
                var normalizedCutoff = AsUnspecified(cutoff);
                query = query.Where(b => b.CreatedAt < normalizedCutoff);
            }

            // project before streaming so the unmapped contents column is never selected
            await foreach (var id in query.Select(b => b.Id).AsAsyncEnumerable().WithCancellation(token))
                yield return id;
        }
    }
}
