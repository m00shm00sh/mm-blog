using System.Data;

using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Storage;

namespace CsSsg.Src.Media;

/// <summary>
/// Supporting helpers for the media repository extensions.
/// </summary>
internal static class RepositorySupport
{
    /// <summary>
    /// The lifecycle columns are <c>timestamp without time zone</c>, so the DateTime kind must be stripped
    /// before Npgsql will write them. Values are produced from <see cref="DateTime.UtcNow"/>, so this
    /// preserves the UTC wall clock.
    /// </summary>
    internal static DateTime AsUnspecified(DateTime value)
        => value.Kind == DateTimeKind.Unspecified ? value : DateTime.SpecifyKind(value, DateTimeKind.Unspecified);

    extension(NpgsqlConnection pgConn)
    {
        /// <summary>
        /// Tries to read Medium contents (with cancellation).
        /// </summary>
        /// <param name="id">blob id</param>
        /// <param name="token">async cancellation token</param>
        /// <returns><see cref="Either"/> <see cref="Failure"/> or a read <see cref="Stream"/></returns>
        internal async Task<Either<Failure, Stream>> FetchMediaBlobByIdAsync(Guid id,
            CancellationToken token)
        {
            const string query =
                """
                    SELECT contents
                    FROM media_blobs
                    WHERE id = @id
                """;
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("id", id);
            var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
            try
            {
                if (!await reader.ReadAsync(token))
                {
                    await reader.DisposeAsync();
                    return Failure.NotFound;
                }

                var stream = await reader.GetStreamAsync(reader.GetOrdinal("contents"), token);
                return new StreamWrappingDataReader(stream, reader);
            }
            catch
            {
                await reader.DisposeAsync();
                throw;
            }
        }

        /// <summary>
        /// Inserts media blob under a caller-supplied name (with cancellation).
        /// <remarks>It does not insert or update the media or revision metadata row itself.</remarks>
        /// </summary>
        /// <param name="id">the blob save name</param>
        /// <param name="data">data stream</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        /// <see cref="Either"/> <see cref="Failure.Conflict"/> when <paramref name="id"/> already exists,
        /// another <see cref="Failure"/> if one occurred, or the inserted <see cref="Guid"/>
        /// </returns>
        internal async Task<Either<Failure, Guid>> InsertMediaBlobAsync(Guid id, Stream data,
            CancellationToken token)
        {
            if (!data.CanSeek || data.Position != 0)
                throw new ArgumentException("stream must be seekable and rewound", nameof(data));
            const string query =
                """
                    INSERT INTO media_blobs (id, contents)
                    VALUES (@id, @contents)
                    ON CONFLICT (id) DO NOTHING
                    RETURNING id
                """;
            await using var cmd = new NpgsqlCommand(query, pgConn);
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("contents", NpgsqlDbType.Bytea, data);
            // no returned row means the id was already taken, i.e. the insert would have overwritten it
            return await PgExecAsync(async static Task<Either<Failure, Guid>>(cmd, ct)
                => await cmd.ExecuteScalarAsync(ct) is Guid result ? result : Failure.Conflict,
                cmd, token);
        }

        /// <summary>
        /// Deletes blobs matching ids.
        /// </summary>
        /// <param name="ids">blob ids to delete</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>list containing ids and their failures (if any)</returns>
        internal async Task<IEnumerable<(Guid, Failure)>> DeleteMediaBlobsAsync(IEnumerable<Guid> ids,
            CancellationToken token)
        {
            const string query =
                """
                    DELETE FROM media_blobs
                    WHERE id = ANY(@ids)
                    RETURNING id
                """;
            await using var cmd = new NpgsqlCommand(query, pgConn);
            var idsArray = ids.ToArray();
            cmd.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, idsArray);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            var matchedIds = new System.Collections.Generic.HashSet<Guid>();
            while (await reader.ReadAsync(token))
            {
                matchedIds.Add(reader.GetGuid(reader.GetOrdinal("id")));
            }

            return idsArray.Select(id =>
                (id, matchedIds.Contains(id) ? default : Failure.NotFound)
            );
        }
    }

    private static async Task<Either<Failure, TR>> PgExecAsync<TR>(
        Func<NpgsqlCommand, CancellationToken, Task<Either<Failure, TR>>> func, NpgsqlCommand cmd,
        CancellationToken token)
    {
        try
        {
            return await func(cmd, token);
        }
        catch (NpgsqlException e)
        {
            var asFailure = e.AsFailure();
            if (asFailure != default)
                return asFailure;
            throw;
        }
    }

    internal static Medium MakeMediaRow(Guid authorId, string slug)
        => new()
        {
            Slug = slug,
            AuthorId = authorId,
        };

    extension(ContentBlob entry)
    {
        internal MediaRevision ToRevisionRow(Guid authorId)
            => new()
            {
                ContentType = entry.ContentType,
                ContentLength = entry.Size.AssertContentLength(),
                Location = entry.ContentLocation,
                AuthorId = authorId
            };

        /// <summary>
        /// Validates metadata before it is persisted.
        /// </summary>
        /// <returns>a <see cref="Failure"/> describing the invalid field, or <c>null</c> when valid</returns>
        internal Failure? CheckValidity()
            => ContentBlobSupport.Validate(entry.Size, entry.ContentType, entry.ContentLocation);
    }

    extension(Medium medium)
    {
        internal Failure? CheckValidity()
        {
            if (string.IsNullOrEmpty(medium.Slug))
                return Failure.Conflict;
            if (medium.Slug.Length > ContentBlobSupport.SLUG_MAXLEN)
                return Failure.TooLong;
            return null;
        }
    }

    extension(MediaRevision revision)
    {
        internal Failure? CheckValidity()
            => ContentBlobSupport.Validate(revision.ContentLength, revision.ContentType, revision.Location);
    }

}
