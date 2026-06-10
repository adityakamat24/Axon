using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace Axon.FastPath;

/// <summary>
/// Production <see cref="IUtteranceEmbedder"/> backed by the all-MiniLM-L6-v2 ONNX int8 model.
///
/// <para><b>Required files</b> (both paths are constructor parameters — download is NOT this class's job):
/// <list type="bullet">
/// <item><description><c>model.onnx</c> — all-MiniLM-L6-v2 quantised int8 (~23 MB), e.g. from
///   <c>sentence-transformers/all-MiniLM-L6-v2</c> ONNX export or ONNX model hub.</description></item>
/// <item><description><c>vocab.txt</c> — standard BERT WordPiece vocabulary (~230 KB), included with
///   the original model or downloadable from HuggingFace.</description></item>
/// </list>
/// </para>
///
/// <para><b>Thread safety:</b> <see cref="InferenceSession"/> is thread-safe for concurrent
/// <see cref="Embed"/> calls. The tokenizer is also stateless.</para>
///
/// <para><b>Isolation:</b> Microsoft.ML.OnnxRuntime is referenced ONLY in Axon.FastPath to avoid
/// native-binary conflicts with other projects in the solution.</para>
/// </summary>
public sealed class OnnxMiniLmEmbedder : IUtteranceEmbedder, IDisposable
{
    private const int MaxTokens = 128; // MiniLM max sequence length
    private const int ClsTokenId = 101;
    private const int SepTokenId = 102;
    private const int PadTokenId = 0;

    private readonly InferenceSession _session;
    private readonly BertTokenizer _tokenizer;
    private bool _disposed;

    /// <param name="onnxModelPath">Path to model.onnx (all-MiniLM-L6-v2 ONNX int8).</param>
    /// <param name="vocabPath">Path to vocab.txt (standard BERT WordPiece vocabulary).</param>
    public OnnxMiniLmEmbedder(string onnxModelPath, string vocabPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(onnxModelPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(vocabPath);

        if (!File.Exists(onnxModelPath))
            throw new FileNotFoundException($"ONNX model not found: {onnxModelPath}", onnxModelPath);
        if (!File.Exists(vocabPath))
            throw new FileNotFoundException($"Vocabulary file not found: {vocabPath}", vocabPath);

        var options = new SessionOptions();
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        _session = new InferenceSession(onnxModelPath, options);

        using var vocabStream = File.OpenRead(vocabPath);
        _tokenizer = BertTokenizer.Create(vocabStream, new BertOptions());
    }

    /// <summary>
    /// Tokenises <paramref name="text"/>, runs inference, and returns the mean-pooled,
    /// L2-normalised sentence embedding.
    /// </summary>
    public float[] Embed(string text)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<float>();

        // Encode with BertTokenizer (addSpecialTokens overload: adds [CLS]/[SEP])
        // Signature: EncodeToIds(string text, int maxTokenCount, bool addSpecialTokens,
        //                        out string normalizedText, out int charsConsumed,
        //                        bool considerPreTokenization, bool considerNormalization)
        var encoded = _tokenizer.EncodeToIds(
            text,
            maxTokenCount: MaxTokens,
            addSpecialTokens: true,
            normalizedText: out _,
            charsConsumed: out _,
            considerPreTokenization: true,
            considerNormalization: true);

        // Build token_ids and attention_mask at MaxTokens length
        int seqLen = Math.Min(encoded.Count, MaxTokens);
        long[] inputIds      = new long[MaxTokens];
        long[] attentionMask = new long[MaxTokens];
        long[] tokenTypeIds  = new long[MaxTokens];

        for (int i = 0; i < seqLen; i++)
        {
            inputIds[i]      = (long)encoded[i];
            attentionMask[i] = 1L;
            tokenTypeIds[i]  = 0L;
        }
        // Pad remainder stays 0 / mask 0

        // DenseTensor<long>(Memory<long>, ReadOnlySpan<int> dimensions, bool reverseStride)
        ReadOnlySpan<int> shape = stackalloc int[] { 1, MaxTokens };
        var inputIdsTensor      = new DenseTensor<long>(inputIds.AsMemory(),      shape, false);
        var attentionMaskTensor = new DenseTensor<long>(attentionMask.AsMemory(), shape, false);
        var tokenTypeIdsTensor  = new DenseTensor<long>(tokenTypeIds.AsMemory(),  shape, false);

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids",      inputIdsTensor),
            NamedOnnxValue.CreateFromTensor("attention_mask", attentionMaskTensor),
            NamedOnnxValue.CreateFromTensor("token_type_ids", tokenTypeIdsTensor),
        };

        using var outputs = _session.Run(inputs);

        // The model outputs "last_hidden_state" shape [1, seq_len, hidden_dim].
        // We mean-pool over the attended tokens (attention_mask==1) to get a [hidden_dim] vector.
        var lastHiddenState = outputs[0].AsEnumerable<float>().ToArray();
        int hiddenDim = lastHiddenState.Length / MaxTokens;

        float[] pooled = new float[hiddenDim];
        int attendedCount = 0;

        for (int t = 0; t < seqLen; t++)
        {
            if (attentionMask[t] == 0) continue;
            for (int d = 0; d < hiddenDim; d++)
                pooled[d] += lastHiddenState[t * hiddenDim + d];
            attendedCount++;
        }

        if (attendedCount > 0)
            for (int d = 0; d < hiddenDim; d++)
                pooled[d] /= attendedCount;

        // L2-normalise
        float norm = 0f;
        for (int d = 0; d < hiddenDim; d++) norm += pooled[d] * pooled[d];
        norm = MathF.Sqrt(norm);
        if (norm > 1e-8f)
            for (int d = 0; d < hiddenDim; d++) pooled[d] /= norm;

        return pooled;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Dispose();
    }
}
