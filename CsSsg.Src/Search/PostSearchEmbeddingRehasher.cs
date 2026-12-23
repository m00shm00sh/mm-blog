using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pgvector;

using CsSsg.Src.Db;

namespace CsSsg.Src.Search;

/// <summary>
/// Rebuilds all stored post embeddings with the configured generator. Model-id changes are already detected by
/// the background worker; this service forces a full rebuild for migrations or recovery.
/// </summary>
internal sealed class PostSearchEmbeddingRehasher(
    AppDbContext db,
    PostSearchEmbeddingProcessor processor,
    IEmbeddingGenerator generator,
    IOptions<SearchOptions> options)
{
    internal async Task<int> RehashAllAsync(CancellationToken token = default)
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

        await db.PostSearchDocuments.ExecuteUpdateAsync(setters => setters
            .SetProperty(d => d.Embedding, (Vector?)null)
            .SetProperty(d => d.EmbeddingModel, (string?)null)
            .SetProperty(d => d.EmbeddedAt, (DateTime?)null)
            .SetProperty(d => d.EmbeddingAttemptedAt, (DateTime?)null), token);
        return await processor.ProcessPendingAsync(token);
    }
}
