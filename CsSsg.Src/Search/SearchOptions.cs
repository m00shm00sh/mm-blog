namespace CsSsg.Src.Search;

/// <summary>
/// Configuration for hybrid post search and embedding backfill.
/// </summary>
public sealed class SearchOptions
{
    public const string SectionName = "Search";

    /// <summary>Maximum token dimensionality accepted by the search schema.</summary>
    public const int EmbeddingDimensions = 384;

    public int DefaultLimit { get; set; } = 20;

    /// <summary>Hard upper bound for requested page size; requests above it are clamped.</summary>
    public int MaxLimit { get; set; } = 100;

    public int MaxQueryLength { get; set; } = 512;

    public int RrfK { get; set; } = 60;

    public double LexicalWeight { get; set; } = 1.0;

    public double VectorWeight { get; set; } = 0.7;

    /// <summary>Cosine distance cutoff for vector candidates; lower values require closer embeddings.</summary>
    public double MaxVectorDistance { get; set; } = 0.8;

    public int CandidateMultiplier { get; set; } = 4;

    public int MinCandidateLimit { get; set; } = 50;

    public int MaxCandidateLimit { get; set; } = 500;

    public EmbeddingOptions Embeddings { get; set; } = new();
}

/// <summary>
/// Embedding provider and backfill worker configuration.
/// </summary>
public sealed class EmbeddingOptions
{
    private const string ProviderNone = "none";
    public const string ProviderHashing = "hashing";
    public const string ProviderBgeOnnx = "bge-onnx";

    public bool Enabled { get; set; }

    /// <summary>Built-in provider selector. External providers replace the DI registration directly.</summary>
    public string Provider { get; set; } = ProviderNone;

    public int Dimensions { get; set; } = SearchOptions.EmbeddingDimensions;

    public int MaxInputCharacters { get; set; } = 8000;

    /// <summary>Path to the BGE ONNX model used by the bge-onnx provider.</summary>
    public string ModelPath { get; set; } = string.Empty;

    /// <summary>Path to the BERT WordPiece vocabulary file used by the bge-onnx provider.</summary>
    public string TokenizerPath { get; set; } = string.Empty;

    public int BatchSize { get; set; } = 16;

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);
}
