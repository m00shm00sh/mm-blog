using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Storage;
using static RepositorySupport;

[SuppressMessage("ReSharper", "BitwiseOperatorOnEnumWithoutFlags")]
internal static partial class RepositoryExtensions
{
    extension(AppDbContext ctx)
    {
        /// <summary>
        /// Records a blob operation in the transient in-flight journal.
        /// </summary>
        /// <param name="location">blob location returned by the storage handler's naming scheme</param>
        /// <param name="state">whether the operation is a write or a delete</param>
        /// <param name="startedAt">optional backdated start time; defaults to the database clock</param>
        /// <param name="token">async cancellation token</param>
        internal async Task RegisterInflightBlobAsync(string location, InflightBlobState state, DateTime? startedAt,
            CancellationToken token)
        {
            const string query =
                """
                    INSERT INTO inflight_blobs (location, state, started_at)
                    VALUES (@location, @state, COALESCE(@started_at, now()))
                    ON CONFLICT (location) DO NOTHING
                """;
            var pgConn = await ctx.GetPostgresConnectionAsync(token);
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("location", location);
            cmd.Parameters.AddWithValue("state", state);
            object startedAtValue = startedAt is { } ts
                ? AsUnspecified(ts)
                : DBNull.Value;
            cmd.Parameters.AddWithValue("started_at", NpgsqlDbType.Timestamp, startedAtValue);
            await cmd.ExecuteNonQueryAsync(token);
        }

        /// <summary>
        /// Records a blob write before the blob is stored.
        /// </summary>
        /// <remarks>
        /// The row is removed when the metadata commit succeeds. If the save is abandoned before that, the
        /// collector sees the row after the grace period and deletes the orphaned blob.
        /// </remarks>
        private Task RegisterInflightWriteAsync(string location, CancellationToken token)
            => ctx.RegisterInflightBlobAsync(location, InflightBlobState.PendingWrite, null, token);

        /// <summary>
        /// Tries to record a blob write, converting database errors into failures.
        /// </summary>
        /// <returns><see cref="Failure"/> when the journal write failed, otherwise <c>null</c></returns>
        internal async Task<Failure?> TryRegisterInflightWriteAsync(string location, CancellationToken token)
        {
            try
            {
                await ctx.RegisterInflightWriteAsync(location, token);
                return null;
            }
            catch (NpgsqlException e)
            {
                var failure = e.AsFailure();
                if (failure != default)
                    return failure;
                throw;
            }
        }

        /// <summary>
        /// Records metadata deletes that still need their blobs removed.
        /// </summary>
        /// <remarks>Call inside the metadata delete transaction so the rows commit or roll back with it.</remarks>
        /// <param name="locations">blob locations from the deleted revisions</param>
        /// <param name="token">async cancellation token</param>
        internal async Task RegisterInflightDeletesAsync(IEnumerable<string> locations, CancellationToken token)
        {
            var distinct = locations.Distinct(StringComparer.Ordinal).ToArray();
            if (distinct.Length == 0)
                return;
            const string query =
                """
                    INSERT INTO inflight_blobs (location, state)
                    SELECT l, @state
                    FROM unnest(@locations) AS l
                    ON CONFLICT (location) DO NOTHING
                """;
            var pgConn = await ctx.GetPostgresConnectionAsync(token);
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("locations", NpgsqlDbType.Array | NpgsqlDbType.Text, distinct);
            cmd.Parameters.AddWithValue("state", InflightBlobState.PendingDelete);
            await cmd.ExecuteNonQueryAsync(token);
        }

        /// <summary>
        /// Removes journal rows whose operation has completed.
        /// </summary>
        /// <param name="locations">blob locations to forget</param>
        /// <param name="token">async cancellation token</param>
        internal async Task RemoveInflightBlobsAsync(IEnumerable<string> locations, CancellationToken token)
        {
            var distinct = locations.Distinct(StringComparer.Ordinal).ToArray();
            if (distinct.Length == 0)
                return;
            const string query = "DELETE FROM inflight_blobs WHERE location = ANY(@locations)";
            var pgConn = await ctx.GetPostgresConnectionAsync(token);
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("locations", NpgsqlDbType.Array | NpgsqlDbType.Text, distinct);
            await cmd.ExecuteNonQueryAsync(token);
        }

        /// <summary>
        /// Removes journal rows for handler deletes that succeeded or found the blob already gone.
        /// </summary>
        /// <param name="results">handler delete results</param>
        /// <param name="token">async cancellation token</param>
        internal Task RemoveCompletedInflightBlobsAsync(IEnumerable<(string Location, Failure Failure)> results,
            CancellationToken token)
        {
            var completed = results
                .Where(r => r.Failure is 0 or Failure.NotFound)
                .Select(r => r.Location)
                .ToArray();
            return ctx.RemoveInflightBlobsAsync(completed, token);
        }

        /// <summary>
        /// Lists a page of journal rows older than <paramref name="cutoff"/> using a keyset cursor.
        /// </summary>
        /// <param name="cutoff">only rows started before this instant are eligible</param>
        /// <param name="afterStartedAt">cursor start time from the previous page</param>
        /// <param name="afterLocation">cursor location from the previous page; empty for the first page</param>
        /// <param name="limit">maximum rows to return</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>rows ordered by start time and location</returns>
        internal async Task<IReadOnlyList<InflightBlobRow>> ListStaleInflightBlobsAsync(DateTime cutoff,
            DateTime afterStartedAt, string afterLocation, int limit, CancellationToken token)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

            // started_at is timestamp without time zone, so Npgsql rejects Kind=Utc parameters
            var normalizedCutoff = AsUnspecified(cutoff);
            var query = ctx.InflightBlobs
                .AsNoTracking()
                .Where(b => b.StartedAt < normalizedCutoff);

            // ReSharper disable once InvertIf
            if (afterLocation.Length != 0)
            {
                var normalizedCursor = AsUnspecified(afterStartedAt);
                // keyset predicate equivalent to (started_at, location) > (cursor, location)
                query = query.Where(b => b.StartedAt > normalizedCursor
                    || (b.StartedAt == normalizedCursor
                        && string.Compare(b.Location, afterLocation) > 0));
            }

            return await query
                .OrderBy(b => b.StartedAt)
                .ThenBy(b => b.Location)
                .Take(limit)
                .Select(b => new InflightBlobRow(b.StartedAt, b.Location))
                .ToListAsync(token);
        }
    }
}
