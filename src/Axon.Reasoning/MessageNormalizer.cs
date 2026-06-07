using Axon.Core;

namespace Axon.Reasoning;

/// <summary>
/// Normalizes a conversation <see cref="Turn"/> list for the Anthropic Messages API, which requires message
/// roles to ALTERNATE (strict-validating gateways/proxies reject two consecutive same-role messages with a
/// 400). The orchestrator can legitimately store back-to-back same-role turns across calls — most notably a
/// turn that ends mid-tool-call (stop_reason == max_tokens, or the round cap) stores a synthetic
/// <c>user(tool_result)</c> closer, then the NEXT turn appends the <c>user(transcript)</c>. Coalescing adjacent
/// same-role turns into one message (blocks concatenated in order) right before the request keeps the wire
/// well-formed regardless of how the store buffered it.
///
/// <para>Block order is preserved, so a coalesced user message keeps its <c>tool_result</c> block(s) FIRST
/// (they were appended first) — satisfying the rule that a tool_result sits in the user message immediately
/// after the assistant <c>tool_use</c>. Pure + allocation-light; the store itself is left untouched (it stays
/// a faithful append log).</para>
/// </summary>
public static class MessageNormalizer
{
    public static IReadOnlyList<Turn> CoalesceAdjacentSameRole(IReadOnlyList<Turn> turns)
    {
        ArgumentNullException.ThrowIfNull(turns);
        var result = new List<Turn>(turns.Count);
        foreach (Turn turn in turns)
        {
            if (result.Count > 0 && string.Equals(result[^1].Role, turn.Role, StringComparison.Ordinal))
            {
                Turn prev = result[^1];
                var merged = new List<TurnBlock>(prev.Blocks.Count + turn.Blocks.Count);
                merged.AddRange(prev.Blocks);
                merged.AddRange(turn.Blocks);
                result[^1] = new Turn(prev.Role, merged);
            }
            else
            {
                result.Add(turn);
            }
        }
        return result;
    }
}
