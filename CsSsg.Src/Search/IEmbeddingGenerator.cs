namespace CsSsg.Src.Search;

/// <summary>
/// Pluggable app-side embedding generator. The model id and dimensions must remain stable across processes
/// sharing a database, because they are stored with each document embedding.
/// </summary>
public interface IEmbeddingGenerator
{
    string ModelId { get; }

    int Dimensions { get; }

    Task<float[]> EmbedAsync(string text, CancellationToken token);
}

/// <summary>
/// Placeholder used when embeddings are disabled or no provider has been registered.
/// </summary>
internal sealed class NullEmbeddingGenerator : IEmbeddingGenerator
{
    public string ModelId => string.Empty;

    public int Dimensions => 0;

    public Task<float[]> EmbedAsync(string text, CancellationToken token)
        => throw new InvalidOperationException("no embedding generator is configured");
}
