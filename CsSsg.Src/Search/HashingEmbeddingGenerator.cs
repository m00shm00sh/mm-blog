namespace CsSsg.Src.Search;

/// <summary>
/// Deterministic local embedding provider based on signed feature hashing. It provides a dependency-free
/// vector branch for development and small deployments; a semantic provider can replace the DI registration.
/// </summary>
internal sealed class HashingEmbeddingGenerator(int dimensions) : IEmbeddingGenerator
{
    private const string DefaultModelId = "hashing-v1";

    public string ModelId => DefaultModelId;

    public int Dimensions { get; } = dimensions > 0
        ? dimensions
        : throw new ArgumentOutOfRangeException(nameof(dimensions));

    public Task<float[]> EmbedAsync(string text, EmbeddingInputKind kind, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var vector = new float[Dimensions];
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var tokenBuffer = new System.Text.StringBuilder();

        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                tokenBuffer.Append(char.ToLowerInvariant(ch));
            }
            else if (tokenBuffer.Length > 0)
            {
                AddToken(counts, tokenBuffer.ToString());
                tokenBuffer.Clear();
            }
        }
        if (tokenBuffer.Length > 0)
            AddToken(counts, tokenBuffer.ToString());

        foreach (var (term, count) in counts)
        {
            var hash = Fnv_1a_64(term);
            var bucket = (int)(hash % (ulong)Dimensions);
            var sign = (hash & (1UL << 63)) == 0 ? 1f : -1f;
            vector[bucket] += sign * (1f + MathF.Log(count, 2f));
        }

        NormalizeOrFallback(vector);
        return Task.FromResult(vector);
    }

    private static void AddToken(Dictionary<string, int> counts, string term)
        => counts[term] = counts.TryGetValue(term, out var count) ? count + 1 : 1;

    private static void NormalizeOrFallback(float[] vector)
    {
        var sumSquares = vector.Sum(value => value * value);
        if (sumSquares == 0)
        {
            vector[0] = 1f;
            return;
        }
        var inverseNorm = 1f / MathF.Sqrt(sumSquares);
        for (var i = 0; i < vector.Length; i++)
            vector[i] *= inverseNorm;
    }

    private static ulong Fnv_1a_64(string value)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis;
        foreach (var ch in value)
        {
            hash ^= ch;
            hash *= prime;
        }
        return hash;
    }
}
