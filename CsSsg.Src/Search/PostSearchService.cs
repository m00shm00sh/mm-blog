using System.Security.Claims;
using LanguageExt;
using Microsoft.Extensions.Options;

using CsSsg.Src.Db;
using CsSsg.Src.Observability;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Search;

/// <summary>
/// Application-level post search: validates/normalizes the query, optionally embeds it, and delegates ranking
/// and permission filtering to the database.
/// </summary>
internal sealed class PostSearchService(
    AppDbContext db,
    IEmbeddingGenerator embeddings,
    IOptions<SearchOptions> options,
    AppMetrics metrics,
    ILogger<PostSearchService> logger)
{
    internal async Task<Either<Failure, PostSearchResponse>> SearchAsync(
        ClaimsPrincipal? user, string? query, int limit = 0, string? cursor = null,
        CancellationToken token = default)
    {
        using var operation = ContentOperation.Start(metrics, "post", "search");
        var opts = options.Value;
        var normalizedQuery = query?.Trim() ?? string.Empty;
        if (normalizedQuery.Length == 0)
            return operation.Track(Either<Failure, PostSearchResponse>.Right(
                new PostSearchResponse(string.Empty, [], false)));
        if (normalizedQuery.Length > opts.MaxQueryLength)
            return operation.Track(Either<Failure, PostSearchResponse>.Left(Failure.TooLong));

        var effectiveLimit = limit <= 0 ? opts.DefaultLimit : Math.Min(limit, opts.MaxLimit);

        float[]? queryEmbedding = null;
        string? embeddingModel = null;
        if (opts.Embeddings.Enabled && !string.IsNullOrWhiteSpace(embeddings.ModelId))
        {
            if (embeddings.Dimensions != SearchOptions.EmbeddingDimensions)
            {
                logger.LogWarning(
                    "Embedding generator {ModelId} has {Dimensions} dimensions; expected {Expected}",
                    embeddings.ModelId, embeddings.Dimensions, SearchOptions.EmbeddingDimensions);
            }
            else
            {
                try
                {
                    var vector = await embeddings.EmbedAsync(
                        normalizedQuery, EmbeddingInputKind.Query, token);
                    if (EmbeddingVectorLiteral.IsValid(vector, SearchOptions.EmbeddingDimensions))
                    {
                        queryEmbedding = vector;
                        embeddingModel = embeddings.ModelId;
                    }
                    else
                    {
                        logger.LogWarning(
                            "Embedding generator {ModelId} returned an invalid query vector", embeddings.ModelId);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Post search query embedding failed; falling back to lexical search");
                }
            }
        }

        var fingerprint = PostSearchCursorCodec.BuildFingerprint(normalizedQuery, opts, embeddingModel);
        PostSearchCursor? position = null;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!PostSearchCursorCodec.TryDecode(cursor, fingerprint, out var decoded))
            {
                return operation.Track(Either<Failure, PostSearchResponse>.Left(Failure.BadRequest));
            }
            position = decoded;
        }

        var page = await db.SearchContentAsync(
            user, normalizedQuery, queryEmbedding, embeddingModel, opts,
            effectiveLimit, position, token);
        var nextCursor = page.Next is { } next
            ? PostSearchCursorCodec.Encode(next, fingerprint)
            : null;
        operation.SetResult("success");
        return new PostSearchResponse(normalizedQuery, page.Results, queryEmbedding is not null, nextCursor);
    }
}
