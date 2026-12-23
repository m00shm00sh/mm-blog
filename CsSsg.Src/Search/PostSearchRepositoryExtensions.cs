using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.Observability;
using CsSsg.Src.Post;

namespace CsSsg.Src.Search;

internal static class PostSearchRepositoryExtensions
{
    private const int RrfScorePrecision = 12;

    extension(AppDbContext ctx)
    {
        /// <summary>
        /// Runs a hybrid search over accessible posts. PostgreSQL computes the lexical and vector candidate
        /// lists (including permission filtering and ranking); reciprocal rank fusion runs after both EF queries
        /// return. A null query embedding limits the search to the lexical branch.
        /// </summary>
        internal async Task<PostSearchPage> SearchContentAsync(
            ClaimsPrincipal? user, string query, float[]? queryEmbedding, string? embeddingModel,
            SearchOptions options, int limit, PostSearchCursor? cursor, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.post.search", "select");
            var access = user.ResolveSearchAccess();
            var branchLimit = Math.Min(
                options.MaxCandidateLimit,
                Math.Max(options.MinCandidateLimit, limit * options.CandidateMultiplier));

            var accessiblePosts = ctx.Posts.AsNoTracking().WhereAccessibleBy(access);

            var lexicalQuery =
                from d in ctx.PostSearchDocuments.AsNoTracking()
                join p in accessiblePosts on d.PostId equals p.Id
                where d.SearchTsv.Matches(EF.Functions.WebSearchToTsQuery("english", query))
                orderby d.SearchTsv.RankCoverDensity(
                    EF.Functions.WebSearchToTsQuery("english", query)) descending, d.PostId
                select d.PostId;
            var lexicalIds = await lexicalQuery.Take(branchLimit).ToListAsync(token);

            IReadOnlyList<Guid> vectorIds = [];
            if (queryEmbedding is not null && embeddingModel is not null)
            {
                var queryVector = new Vector(queryEmbedding);
                var vectorQuery =
                    from d in ctx.PostSearchDocuments.AsNoTracking()
                    join p in accessiblePosts on d.PostId equals p.Id
                    where d.Embedding != null
                          && d.EmbeddingModel == embeddingModel
                          && d.Embedding.CosineDistance(queryVector) <= options.MaxVectorDistance
                    orderby d.Embedding!.CosineDistance(queryVector), d.PostId
                    select d.PostId;
                vectorIds = await vectorQuery.Take(branchLimit).ToListAsync(token);
            }

            var fused = FuseCandidates(lexicalIds, vectorIds, options);
            if (cursor is { } position)
            {
                fused = [.. fused.Where(hit =>
                {
                    var scoreComparison = hit.Score.CompareTo(position.Score);
                    return scoreComparison < 0
                        || (scoreComparison == 0 && hit.PostId.CompareTo(position.PostId) > 0);
                })];
            }
            var page = fused.Take(limit).ToList();
            if (page.Count == 0)
            {
                operation.SetResult("success");
                return new PostSearchPage([], null);
            }
            var nextCursor = fused.Count > page.Count
                ? new PostSearchCursor(page[^1].Score, page[^1].PostId)
                : (PostSearchCursor?)null;

            var pageIds = page.Select(hit => hit.PostId).ToList();
            var rows = await (
                from p in ctx.Posts.AsNoTracking()
                join d in ctx.PostSearchDocuments.AsNoTracking() on p.Id equals d.PostId
                where pageIds.Contains(p.Id)
                select new
                {
                    PostId = p.Id,
                    p.Slug,
                    d.Title,
                    AuthorHandle = p.Author.Email,
                    p.UpdatedAt,
                    RevisionCount = p.NumberOfRevisions,
                    Tags = p.Tags.Select(t => t.Tag).ToList()
                }).ToListAsync(token);
            var rowsById = rows.ToDictionary(row => row.PostId);
            var results = new List<PostSearchResult>(page.Count);
            foreach (var hit in page)
            {
                if (!rowsById.TryGetValue(hit.PostId, out var row))
                    continue;
                results.Add(new PostSearchResult(
                    Slug: row.Slug,
                    Title: row.Title,
                    AuthorHandle: row.AuthorHandle,
                    LastModified: new DateTimeOffset(
                        DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc)),
                    RevisionCount: row.RevisionCount,
                    Tags: row.Tags,
                    Score: hit.Score));
            }
            operation.SetResult("success");
            return new PostSearchPage(results, nextCursor);
        }
    }

    private static List<(Guid PostId, double Score)> FuseCandidates(
        IReadOnlyList<Guid> lexicalIds, IReadOnlyList<Guid> vectorIds, SearchOptions options)
    {
        var scores = new Dictionary<Guid, double>();
        for (var i = 0; i < lexicalIds.Count; i++)
        {
            var postId = lexicalIds[i];
            var contribution = options.LexicalWeight / (options.RrfK + i + 1);
            scores[postId] = scores.GetValueOrDefault(postId) + contribution;
        }
        for (var i = 0; i < vectorIds.Count; i++)
        {
            var postId = vectorIds[i];
            var contribution = options.VectorWeight / (options.RrfK + i + 1);
            scores[postId] = scores.GetValueOrDefault(postId) + contribution;
        }
        return [.. scores
            .Select(entry => (PostId: entry.Key, Score: NormalizeScore(entry.Value)))
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.PostId)];
    }

    private static double NormalizeScore(double score)
        => Math.Round(score, RrfScorePrecision, MidpointRounding.AwayFromZero);
}
