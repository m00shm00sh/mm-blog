using NpgsqlTypes;
using Pgvector;

namespace CsSsg.Src.Db;

/// <summary>
/// Searchable snapshot of a post's latest revision. Rows are maintained by database triggers; embeddings are
/// filled asynchronously by the search embedding worker.
/// </summary>
public class PostSearchDocument
{
    public Guid PostId { get; set; }

    public Guid RevisionId { get; set; }

    public string Title { get; set; } = null!;

    public string Contents { get; set; } = null!;

    public string? EmbeddingModel { get; set; }

    public NpgsqlTsVector SearchTsv { get; set; } = null!;

    public Vector? Embedding { get; set; }

    public DateTime? EmbeddedAt { get; set; }

    public DateTime? EmbeddingAttemptedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
