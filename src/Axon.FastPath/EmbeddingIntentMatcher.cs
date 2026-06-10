namespace Axon.FastPath;

/// <summary>
/// Tier-1 embedding-based intent matcher. Computes cosine similarity between the
/// query embedding and per-intent exemplar embeddings, then returns the best-matching
/// intent if:
///   (a) best score >= <see cref="ConfidenceThreshold"/>, AND
///   (b) margin over second-best >= <see cref="MarginThreshold"/> (ambiguity guard).
///
/// If either condition is not met, returns null (fall through to LLM).
/// Precision over recall — a wrong fast-path action is worse than a slow correct one.
/// </summary>
public sealed class EmbeddingIntentMatcher
{
    /// <summary>Default cosine-similarity threshold (~0.78).</summary>
    public const float DefaultConfidenceThreshold = 0.78f;

    /// <summary>
    /// Default minimum margin between best and second-best score.
    /// Low margin means ambiguity — fall through.
    /// </summary>
    public const float DefaultMarginThreshold = 0.05f;

    private readonly IUtteranceEmbedder _embedder;
    private readonly IReadOnlyList<(string IntentName, float[] Centroid)> _centroids;
    private readonly float _confidenceThreshold;
    private readonly float _marginThreshold;

    /// <param name="embedder">The embedding model to use.</param>
    /// <param name="intentExemplars">
    ///   Map of intent name → list of exemplar strings. The centroid (mean embedding) is
    ///   computed once at construction time.
    /// </param>
    /// <param name="confidenceThreshold">Override for the cosine-similarity cut-off.</param>
    /// <param name="marginThreshold">Override for the margin cut-off.</param>
    public EmbeddingIntentMatcher(
        IUtteranceEmbedder embedder,
        IReadOnlyDictionary<string, IReadOnlyList<string>> intentExemplars,
        float confidenceThreshold = DefaultConfidenceThreshold,
        float marginThreshold = DefaultMarginThreshold)
    {
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentNullException.ThrowIfNull(intentExemplars);

        _embedder = embedder;
        _confidenceThreshold = confidenceThreshold;
        _marginThreshold = marginThreshold;
        _centroids = BuildCentroids(embedder, intentExemplars);
    }

    /// <summary>
    /// Returns (intentName, confidence) if a clear winner is found above the thresholds,
    /// or null if the match is absent or ambiguous.
    /// </summary>
    public (string IntentName, float Confidence)? TryMatch(string normalizedText)
    {
        if (string.IsNullOrWhiteSpace(normalizedText) || _centroids.Count == 0)
            return null;

        float[] query = _embedder.Embed(normalizedText);

        float best = float.MinValue;
        float secondBest = float.MinValue;
        string bestIntent = string.Empty;

        foreach (var (intentName, centroid) in _centroids)
        {
            float score = CosineSimilarity(query, centroid);
            if (score > best)
            {
                secondBest = best;
                best = score;
                bestIntent = intentName;
            }
            else if (score > secondBest)
            {
                secondBest = score;
            }
        }

        float margin = best - secondBest;

        if (best >= _confidenceThreshold && margin >= _marginThreshold)
            return (bestIntent, best);

        return null;
    }

    // ── Cosine similarity ─────────────────────────────────────────────────────

    internal static float CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0f;

        float dot = 0f, na = 0f, nb = 0f;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na  += a[i] * a[i];
            nb  += b[i] * b[i];
        }

        float denom = MathF.Sqrt(na) * MathF.Sqrt(nb);
        return denom < 1e-8f ? 0f : dot / denom;
    }

    // ── Centroid computation ──────────────────────────────────────────────────

    private static IReadOnlyList<(string, float[])> BuildCentroids(
        IUtteranceEmbedder embedder,
        IReadOnlyDictionary<string, IReadOnlyList<string>> intentExemplars)
    {
        var result = new List<(string, float[])>(intentExemplars.Count);
        foreach (var (intent, exemplars) in intentExemplars)
        {
            if (exemplars == null || exemplars.Count == 0) continue;

            float[]? sum = null;
            int count = 0;
            foreach (string ex in exemplars)
            {
                if (string.IsNullOrWhiteSpace(ex)) continue;
                float[] v = embedder.Embed(ex);
                if (sum == null)
                {
                    sum = new float[v.Length];
                }
                else if (sum.Length != v.Length)
                {
                    continue; // dimension mismatch — skip
                }
                for (int i = 0; i < v.Length; i++)
                    sum[i] += v[i];
                count++;
            }
            if (sum == null || count == 0) continue;

            // Normalise the centroid
            float norm = 0f;
            for (int i = 0; i < sum.Length; i++) norm += sum[i] * sum[i];
            norm = MathF.Sqrt(norm);
            if (norm > 1e-8f)
                for (int i = 0; i < sum.Length; i++) sum[i] /= norm;

            result.Add((intent, sum));
        }
        return result;
    }
}
