using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace CsSsg.Src.Search;

/// <summary>
/// CPU ONNX Runtime implementation of BAAI/bge-small-en-v1.5. The model expects BERT WordPiece inputs and
/// returns a 384-dimensional sentence embedding from the CLS token, normalized for cosine similarity.
/// Query inputs use the retrieval instruction recommended by the model card; documents use raw text.
/// </summary>
internal sealed class BgeOnnxEmbeddingGenerator : IEmbeddingGenerator, IDisposable
{
    private const string DefaultModelId = "bge-small-en-v1.5-retrieval-v1";
    internal const string QueryInstruction = "Represent this sentence for searching relevant passages: ";
    private const int MaxTokens = 512;
    private const string LastHiddenStateName = "last_hidden_state";

    private readonly BertTokenizer _tokenizer;
    private readonly InferenceSession _session;
    private readonly object _tokenizerGate = new();

    public BgeOnnxEmbeddingGenerator(string modelPath, string tokenizerPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            throw new ArgumentException("BGE model path is required", nameof(modelPath));
        if (string.IsNullOrWhiteSpace(tokenizerPath))
            throw new ArgumentException("BGE tokenizer vocabulary path is required", nameof(tokenizerPath));
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("BGE ONNX model not found", modelPath);
        if (!File.Exists(tokenizerPath))
            throw new FileNotFoundException("BGE tokenizer vocabulary not found", tokenizerPath);

        _tokenizer = BertTokenizer.Create(tokenizerPath);
        _session = new InferenceSession(modelPath);
        if (!_session.OutputMetadata.TryGetValue(LastHiddenStateName, out var outputMetadata)
            || outputMetadata.Dimensions.Length != 3
            || outputMetadata.Dimensions[2] != SearchOptions.EmbeddingDimensions)
        {
            _session.Dispose();
            throw new InvalidOperationException(
                "BGE ONNX model must expose a last_hidden_state output with 384 dimensions");
        }
    }

    public string ModelId => DefaultModelId;

    public int Dimensions => SearchOptions.EmbeddingDimensions;

    public Task<float[]> EmbedAsync(string text, EmbeddingInputKind kind, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.Run(() => Embed(text, kind, token), token);
    }

    internal float[] Embed(string text, EmbeddingInputKind kind, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var prompt = FormatPrompt(text, kind);
        var tokenIds = EncodeTokens(prompt);
        var sequenceLength = tokenIds.Count;
        var shape = new[] { 1, sequenceLength };
        var inputIds = tokenIds.Select(id => (long)id).ToArray();
        var attentionMask = Enumerable.Repeat(1L, sequenceLength).ToArray();
        var tokenTypeIds = new long[sequenceLength];

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, shape)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask, shape)),
            NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(tokenTypeIds, shape))
        };
        using var results = _session.Run(inputs);
        var output = results.First(result => result.Name == LastHiddenStateName).AsTensor<float>();
        var embedding = output.AsEnumerable<float>().Take(Dimensions).ToArray();
        Normalize(embedding);
        token.ThrowIfCancellationRequested();
        return embedding;
    }

    internal static string FormatPrompt(string text, EmbeddingInputKind kind)
        => kind == EmbeddingInputKind.Query ? QueryInstruction + text : text;

    private IReadOnlyList<int> EncodeTokens(string prompt)
    {
        lock (_tokenizerGate)
        {
            var encoded = _tokenizer.EncodeToIds(prompt, true, true, true);
            if (encoded.Count <= MaxTokens)
                return encoded;
            var truncated = encoded.Take(MaxTokens - 1).ToList();
            truncated.Add(_tokenizer.SeparatorTokenId);
            return truncated;
        }
    }

    private static void Normalize(float[] embedding)
    {
        var sumSquares = 0d;
        foreach (var value in embedding)
        {
            if (!float.IsFinite(value))
                throw new InvalidOperationException("BGE model produced a non-finite embedding");
            sumSquares += value * value;
        }
        if (sumSquares <= 0 || !double.IsFinite(sumSquares))
            throw new InvalidOperationException("BGE model produced a zero-norm embedding");
        var inverseNorm = (float)(1.0 / Math.Sqrt(sumSquares));
        for (var i = 0; i < embedding.Length; i++)
            embedding[i] *= inverseNorm;
    }

    public void Dispose() => _session.Dispose();
}
