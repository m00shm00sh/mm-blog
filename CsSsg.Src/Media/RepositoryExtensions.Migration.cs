using Microsoft.EntityFrameworkCore;
using Npgsql;

using CsSsg.Src.Db;
using CsSsg.Src.Storage;

namespace CsSsg.Src.Media;

internal readonly record struct MediaMigrationRow(Guid RevisionId, string Location, int ContentLength);

internal static partial class RepositoryExtensions
{
    extension(AppDbContext ctx)
    {
        /// <summary>
        /// Pages media revisions whose blob location still uses the given storage prefix.
        /// </summary>
        internal async Task<IReadOnlyList<MediaMigrationRow>> ListMediaRevisionsForMigrationAsync(
            string locationPrefix, Guid afterRevisionId, int limit, CancellationToken token)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

            const string query =
                """
                    SELECT id, location, content_length
                    FROM media_revisions
                    WHERE left(location, length(@prefix)) = @prefix
                      AND id > @after_id
                    ORDER BY id
                    LIMIT @limit
                """;
            var pgConn = await ctx.GetPostgresConnectionAsync(token);
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("prefix", locationPrefix);
            cmd.Parameters.AddWithValue("after_id", afterRevisionId);
            cmd.Parameters.AddWithValue("limit", limit);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            var rows = new List<MediaMigrationRow>();
            while (await reader.ReadAsync(token))
            {
                rows.Add(new MediaMigrationRow(
                    reader.GetGuid(reader.GetOrdinal("id")),
                    reader.GetString(reader.GetOrdinal("location")),
                    reader.GetInt32(reader.GetOrdinal("content_length"))));
            }
            return rows;
        }

        /// <summary>
        /// Atomically points a revision at its new location, completes the destination write journal entry, and
        /// records the old location for deletion. Returns false when the revision changed concurrently.
        /// </summary>
        internal async Task<bool> TryMoveMediaRevisionLocationAsync(Guid revisionId, string oldLocation,
            string newLocation, CancellationToken token)
        {
            await using var tx = await ctx.Database.BeginTransactionAsync(token);
            // The revision immutability trigger allows only a location-only update under this local flag.
            await ctx.Database.ExecuteSqlAsync(
                $"SELECT set_config('cs_sg.allow_media_revision_location_update', 'on', true)", token);
            var updated = await ctx.MediaRevisions
                .Where(r => r.Id == revisionId && r.Location == oldLocation)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Location, newLocation), token);
            if (updated == 0)
            {
                await tx.RollbackAsync(token);
                return false;
            }

            // The destination location is now referenced by the revision, so its pending-write journal can be
            // cleared. The source gets a pending-delete entry so a crash before cleanup is retried by the GC.
            await ctx.RemoveInflightBlobsAsync([newLocation], token);
            await ctx.RegisterInflightDeletesAsync([oldLocation], token);
            await tx.CommitAsync(token);
            return true;
        }

        internal Task<bool> IsLocationReferencedAsync(string location, CancellationToken token)
            => ctx.MediaRevisions.AsNoTracking().AnyAsync(r => r.Location == location, token);
    }
}
