using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pgvector;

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
                var vector = await generator.EmbedAsync(input, EmbeddingInputKind.Document, token);
                if (!EmbeddingVectorLiteral.IsValid(vector, generator.Dimensions))
                    throw new InvalidOperationException("embedding generator returned an invalid vector");
                if (await UpdateEmbeddingAsync(generator.ModelId, vector, document, token))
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
        => await db.PostSearchDocuments.AsNoTracking()
            .Where(d => d.EmbeddingModel == null || d.EmbeddingModel != modelId)
            .OrderBy(d => d.EmbeddingAttemptedAt != null)
            .ThenBy(d => d.EmbeddingAttemptedAt)
            .ThenBy(d => d.UpdatedAt)
            .ThenBy(d => d.PostId)
            .Take(Math.Max(1, batchSize))
            .Select(d => new PendingDocument(d.PostId, d.RevisionId, d.Title, d.Contents))
            .ToListAsync(token);

    private async Task<bool> UpdateEmbeddingAsync(
        string modelId, float[] embedding, PendingDocument document, CancellationToken token)
    {
        var now = AsUnspecified(DateTime.UtcNow);
        var vector = new Vector(embedding);
        var updated = await db.PostSearchDocuments
            .Where(d => d.PostId == document.PostId && d.RevisionId == document.RevisionId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(d => d.Embedding, vector)
                .SetProperty(d => d.EmbeddingModel, modelId)
                .SetProperty(d => d.EmbeddedAt, now)
                .SetProperty(d => d.EmbeddingAttemptedAt, now), token);
        return updated > 0;
    }

    private async Task MarkAttemptAsync(PendingDocument document, CancellationToken token)
    {
        var now = AsUnspecified(DateTime.UtcNow);
        await db.PostSearchDocuments
            .Where(d => d.PostId == document.PostId && d.RevisionId == document.RevisionId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(d => d.EmbeddingAttemptedAt, now), token);
    }

    private static DateTime AsUnspecified(DateTime value)
        => DateTime.SpecifyKind(value, DateTimeKind.Unspecified);

    private static string BuildInput(string title, string contents, int maxCharacters)
    {
        var input = title + "\n" + contents;
        var limit = Math.Max(1, maxCharacters);
        return input.Length > limit ? input[..limit] : input;
    }
}
