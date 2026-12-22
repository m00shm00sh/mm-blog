using System.Data;
using System.Security.Claims;
using Npgsql;
using NpgsqlTypes;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Observability;

namespace CsSsg.Src.Search;

internal static class PostSearchRepositoryExtensions
{
    private const string HybridSearchSql =
        """
        WITH search_query AS (
            SELECT websearch_to_tsquery('english', @query) AS tsq
        ),
        accessible AS (
            SELECT p.id, p.slug, p.author_id, p.updated_at, p.num_revs
            FROM posts p
            WHERE p.author_id = @user_id
               OR EXISTS (
                   SELECT 1
                   FROM post_tags pt
                   WHERE pt.post_id = p.id
                     AND pt.tag = ANY(@search_tags)
               )
        ),
        lexical AS (
            SELECT d.post_id,
                   ts_rank_cd(d.search_tsv, sq.tsq) AS rank_score
            FROM post_search_documents d
            JOIN accessible a ON a.id = d.post_id
            CROSS JOIN search_query sq
            WHERE d.search_tsv @@ sq.tsq
            ORDER BY rank_score DESC, d.post_id
            LIMIT @branch_limit
        ),
        lexical_ranked AS (
            SELECT post_id,
                   row_number() OVER (ORDER BY rank_score DESC, post_id) AS rnk
            FROM lexical
        ),
        vector AS (
            SELECT d.post_id,
                   d.embedding <=> CAST(@query_embedding AS vector) AS distance
            FROM post_search_documents d
            JOIN accessible a ON a.id = d.post_id
            WHERE @query_embedding IS NOT NULL
              AND @embedding_model IS NOT NULL
              AND d.embedding IS NOT NULL
              AND d.embedding_model = @embedding_model
              AND d.embedding <=> CAST(@query_embedding AS vector) <= @max_vector_distance
            ORDER BY distance ASC, d.post_id
            LIMIT @branch_limit
        ),
        vector_ranked AS (
            SELECT post_id,
                   row_number() OVER (ORDER BY distance ASC, post_id) AS rnk
            FROM vector
        ),
        fused AS (
            SELECT post_id, SUM(weight) AS score
            FROM (
                SELECT post_id, @lexical_weight / (@rrf_k + rnk) AS weight
                FROM lexical_ranked
                UNION ALL
                SELECT post_id, @vector_weight / (@rrf_k + rnk) AS weight
                FROM vector_ranked
            ) weighted
            GROUP BY post_id
        )
        SELECT a.slug,
               d.title,
               a.author_id,
               u.email AS author_handle,
               a.updated_at,
               a.num_revs,
               COALESCE(
                   (SELECT array_agg(pt.tag::text ORDER BY pt.tag)
                    FROM post_tags pt
                    WHERE pt.post_id = a.id),
                   ARRAY[]::text[]
               ) AS tags,
               f.score
        FROM fused f
        JOIN accessible a ON a.id = f.post_id
        JOIN post_search_documents d ON d.post_id = a.id
        JOIN users u ON u.id = a.author_id
        ORDER BY f.score DESC, a.id
        LIMIT @limit OFFSET @offset
        """;

    extension(AppDbContext ctx)
    {
        /// <summary>
        /// Runs a database-side hybrid search over accessible posts. Lexical and vector candidate lists are
        /// generated in PostgreSQL and fused with reciprocal rank fusion. A null query embedding limits the
        /// search to the lexical branch.
        /// </summary>
        internal async Task<List<PostSearchResult>> SearchContentAsync(
            ClaimsPrincipal? user, string query, float[]? queryEmbedding, string? embeddingModel,
            SearchOptions options, int limit, int offset, CancellationToken token)
        {
            using var operation = RepositoryOperation.Start("repo.post.search", "select");
            var viewer = user ?? AuthenticationExtensions.NullUser;
            if (!viewer.TryGetUidAndSave(out var uid))
            {
                viewer = AuthenticationExtensions.NullUser;
                uid = Guid.Empty;
            }
            var searchTags = viewer.GetRoles(RoleNamespace.Search).Distinct().ToArray();
            var branchLimit = Math.Min(
                options.MaxCandidateLimit,
                Math.Max(options.MinCandidateLimit, (limit + offset) * options.CandidateMultiplier));

            var queryEmbeddingLiteral = queryEmbedding is null
                ? null
                : EmbeddingVectorLiteral.Format(queryEmbedding);

            var connection = await ctx.GetPostgresConnectionAsync(token);
            await using var cmd = new NpgsqlCommand(HybridSearchSql, connection);
            cmd.Parameters.AddWithValue("query", NpgsqlDbType.Text, query);
            cmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, uid);
            cmd.Parameters.AddWithValue(
                "search_tags", NpgsqlDbType.Array | NpgsqlDbType.Text, searchTags);
            cmd.Parameters.AddWithValue("branch_limit", NpgsqlDbType.Integer, branchLimit);
            cmd.Parameters.AddWithValue(
                "query_embedding", NpgsqlDbType.Text,
                (object?)queryEmbeddingLiteral ?? DBNull.Value);
            cmd.Parameters.AddWithValue(
                "embedding_model", NpgsqlDbType.Text,
                (object?)embeddingModel ?? DBNull.Value);
            cmd.Parameters.AddWithValue("rrf_k", NpgsqlDbType.Double, (double)options.RrfK);
            cmd.Parameters.AddWithValue("lexical_weight", NpgsqlDbType.Double, options.LexicalWeight);
            cmd.Parameters.AddWithValue("vector_weight", NpgsqlDbType.Double, options.VectorWeight);
            cmd.Parameters.AddWithValue(
                "max_vector_distance", NpgsqlDbType.Double, options.MaxVectorDistance);
            cmd.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, limit);
            cmd.Parameters.AddWithValue("offset", NpgsqlDbType.Integer, offset);

            var results = new List<PostSearchResult>();
            await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleResult, token);
            while (await reader.ReadAsync(token))
            {
                var updatedAt = reader.GetFieldValue<DateTime>(reader.GetOrdinal("updated_at"));
                results.Add(new PostSearchResult(
                    Slug: reader.GetString(reader.GetOrdinal("slug")),
                    Title: reader.GetString(reader.GetOrdinal("title")),
                    AuthorId: reader.GetFieldValue<Guid>(reader.GetOrdinal("author_id")),
                    AuthorHandle: reader.GetString(reader.GetOrdinal("author_handle")),
                    LastModified: new DateTimeOffset(DateTime.SpecifyKind(updatedAt, DateTimeKind.Utc)),
                    RevisionCount: reader.GetInt32(reader.GetOrdinal("num_revs")),
                    Tags: reader.GetFieldValue<string[]>(reader.GetOrdinal("tags")),
                    Score: reader.GetDouble(reader.GetOrdinal("score"))));
            }
            operation.SetResult("success");
            return results;
        }
    }
}
