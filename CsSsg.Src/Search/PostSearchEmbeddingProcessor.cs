using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

using CsSsg.Src.Db;

namespace CsSsg.Src.Search;

/// <summary>
/// Processes pending search document embeddings in bounded batches. Successful updates are guarded by the
/// revision id that was embedded, so a concurrent post edit cannot be overwritten by a stale embedding.
/// </summary>
internal sealed class PostSearchEmbeddingProcessor(
    AppDbContext db,
    IEmbeddingGenerator generator,
    IOptions<SearchOptions> options,
    ILogger<PostSearchEmbeddingProcessor> logger)
{
    private readonly record struct PendingDocument(
        Guid PostId, Guid RevisionId, string Title, string Contents);

    internal async Task<int> ProcessBatchAsync(CancellationToken token)
    {
        var opts = options.Value;
        if (!opts.Embeddings.Enabled || string.IsNullOrWhiteSpace(generator.ModelId))
            return 0;
        if (generator.Dimensions != SearchOptions.EmbeddingDimensions)
        {
            throw new InvalidOperationException(
                $"embedding generator {generator.ModelId} has {generator.Dimensions} dimensions; " +
                $"the search schema requires {SearchOptions.EmbeddingDimensions}");
        }

        var pending = await FetchPendingAsync(generator.ModelId, opts.Embeddings.BatchSize, token);
        var embeddedCount = 0;
        foreach (var document in pending)
        {
            token.ThrowIfCancellationRequested();
            var input = BuildInput(document.Title, document.Contents, opts.Embeddings.MaxInputCharacters);
            try
            {
                var vector = await generator.EmbedAsync(input, token);
                if (!EmbeddingVectorLiteral.IsValid(vector, generator.Dimensions))
                    throw new InvalidOperationException("embedding generator returned an invalid vector");
                var literal = EmbeddingVectorLiteral.Format(vector);
                if (await UpdateEmbeddingAsync(generator.ModelId, literal, document, token))
                    embeddedCount++;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Post search embedding failed for post {PostId}", document.PostId);
                await MarkAttemptAsync(document, token);
            }
        }
        return embeddedCount;
    }

    internal async Task<int> ProcessPendingAsync(CancellationToken token)
    {
        var opts = options.Value;
        var total = 0;
        while (true)
        {
            var processed = await ProcessBatchAsync(token);
            total += processed;
            if (processed < opts.Embeddings.BatchSize)
                break;
        }
        return total;
    }

    private async Task<List<PendingDocument>> FetchPendingAsync(
        string modelId, int batchSize, CancellationToken token)
    {
        const string query =
            """
            SELECT post_id, revision_id, title, contents
            FROM post_search_documents
            WHERE embedding_model IS NULL OR embedding_model <> @embedding_model
            ORDER BY embedding_attempted_at ASC NULLS FIRST, updated_at ASC, post_id ASC
            LIMIT @batch_size
            """;
        var connection = await db.GetPostgresConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(query, connection);
        cmd.Parameters.AddWithValue("embedding_model", NpgsqlDbType.Text, modelId);
        cmd.Parameters.AddWithValue("batch_size", NpgsqlDbType.Integer, Math.Max(1, batchSize));
        var pending = new List<PendingDocument>();
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            pending.Add(new PendingDocument(
                PostId: reader.GetFieldValue<Guid>(reader.GetOrdinal("post_id")),
                RevisionId: reader.GetFieldValue<Guid>(reader.GetOrdinal("revision_id")),
                Title: reader.GetString(reader.GetOrdinal("title")),
                Contents: reader.GetString(reader.GetOrdinal("contents"))));
        }
        return pending;
    }

    private async Task<bool> UpdateEmbeddingAsync(
        string modelId, string literal, PendingDocument document, CancellationToken token)
    {
        const string update =
            """
            UPDATE post_search_documents
            SET embedding = CAST(@embedding AS vector),
                embedding_model = @embedding_model,
                embedded_at = now(),
                embedding_attempted_at = now()
            WHERE post_id = @post_id AND revision_id = @revision_id
            """;
        var connection = await db.GetPostgresConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(update, connection);
        cmd.Parameters.AddWithValue("embedding", NpgsqlDbType.Text, literal);
        cmd.Parameters.AddWithValue("embedding_model", NpgsqlDbType.Text, modelId);
        cmd.Parameters.AddWithValue("post_id", NpgsqlDbType.Uuid, document.PostId);
        cmd.Parameters.AddWithValue("revision_id", NpgsqlDbType.Uuid, document.RevisionId);
        return await cmd.ExecuteNonQueryAsync(token) > 0;
    }

    private async Task MarkAttemptAsync(PendingDocument document, CancellationToken token)
    {
        const string update =
            """
            UPDATE post_search_documents
            SET embedding_attempted_at = now()
            WHERE post_id = @post_id AND revision_id = @revision_id
            """;
        var connection = await db.GetPostgresConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(update, connection);
        cmd.Parameters.AddWithValue("post_id", NpgsqlDbType.Uuid, document.PostId);
        cmd.Parameters.AddWithValue("revision_id", NpgsqlDbType.Uuid, document.RevisionId);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static string BuildInput(string title, string contents, int maxCharacters)
    {
        var input = title + "\n" + contents;
        var limit = Math.Max(1, maxCharacters);
        return input.Length > limit ? input[..limit] : input;
    }
}
