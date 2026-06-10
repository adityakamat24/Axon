namespace Axon.FastPath;

/// <summary>
/// Seam for computing a sentence embedding vector from a (normalised) utterance.
/// Production implementation: <see cref="OnnxMiniLmEmbedder"/>.
/// Test implementation: any deterministic fake.
/// </summary>
public interface IUtteranceEmbedder
{
    /// <summary>
    /// Returns a unit-normalised embedding vector for <paramref name="text"/>.
    /// Must be thread-safe; may be called concurrently.
    /// </summary>
    float[] Embed(string text);
}
