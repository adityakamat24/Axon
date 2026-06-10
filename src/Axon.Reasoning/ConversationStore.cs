using Axon.Core;

namespace Axon.Reasoning;

/// <summary>
/// Dual-context, thread-safe conversation memory (AXON_PRD.md §12 layer 5 — CaMeL-lite).
///
/// <para>
/// Holds two fully independent channels:
/// <list type="bullet">
///   <item><description><b>Privileged</b> — the channel the model reasons in. It carries the tools,
///   the user's words, and the model's assistant turns (text + tool_use + tool_result echoes).
///   A raw untrusted body must NEVER be appended here (test-enforced invariant upstream).</description></item>
///   <item><description><b>Untrusted</b> — raw web/email/file bodies that the tool-LESS reader distills
///   into structured fields before anything reaches the privileged channel.</description></item>
/// </list>
/// </para>
///
/// <para><b>Thread safety.</b> Every mutation and every snapshot read is serialized under a single
/// per-store lock. The <see cref="Privileged"/> / <see cref="Untrusted"/> properties return immutable
/// point-in-time COPIES, so a caller can enumerate them without holding the lock and without observing
/// later appends (no torn reads, no "collection modified during enumeration").</para>
///
/// <para><b>Rolling window.</b> Each channel keeps at most <c>maxTurns</c> turns (default 24). When an
/// append pushes a channel over the limit, the OLDEST whole turns are trimmed from the front. Trimming
/// obeys two safety rules so the window is always a valid request prefix:
/// <list type="number">
///   <item><description>Trim only WHOLE turns — never a partial turn / never split the block array.</description></item>
///   <item><description>Never split a <c>tool_use</c>→<c>tool_result</c> pair and never trim below the most
///   recent user-turn boundary: trimming always stops at a user turn that does NOT open with a dangling
///   <c>tool_result</c>. A user turn whose first block is a <see cref="TurnToolResult"/> is the second half
///   of an exchange whose <c>tool_use</c> lives in the preceding assistant turn; cutting there would orphan
///   the result, so the front edge is advanced to the next clean user boundary instead.</description></item>
/// </list>
/// Because the cut always lands on a clean user boundary, the most recent user turn (and the exchange it
/// belongs to) is always retained even if that means temporarily holding slightly more than <c>maxTurns</c>
/// turns — correctness of the request prefix wins over a hard cap.</para>
/// </summary>
public sealed class ConversationStore : IConversationStore
{
    /// <summary>Default rolling-window size per channel (turn count).</summary>
    public const int DefaultMaxTurns = 24;

    /// <summary>
    /// Default total-size budget per channel, in characters (~12k tokens). The turn-count cap alone does NOT
    /// bound latency: a single huge tool result (e.g. reading a long file) can be tens of thousands of tokens,
    /// and at 24 turns it would be re-sent and re-processed on EVERY later turn — the agent visibly "gets slow"
    /// and "thinks for a long time". This budget ages such oversized history out once it is no longer the most
    /// recent exchange, so unrelated follow-ups stay fast.
    /// </summary>
    public const int DefaultMaxChars = 48_000;

    private readonly object _gate = new();
    private readonly List<Turn> _privileged = new();
    private readonly List<Turn> _untrusted = new();
    private readonly int _maxTurns;
    private readonly int _maxChars;

    /// <param name="maxTurns">Maximum turns retained per channel before the oldest are trimmed. Must be ≥ 1.</param>
    /// <param name="maxChars">Approximate total-size budget per channel in characters. Must be ≥ 1.</param>
    public ConversationStore(int maxTurns = DefaultMaxTurns, int maxChars = DefaultMaxChars)
    {
        if (maxTurns < 1)
            throw new ArgumentOutOfRangeException(nameof(maxTurns), maxTurns, "maxTurns must be at least 1.");
        if (maxChars < 1)
            throw new ArgumentOutOfRangeException(nameof(maxChars), maxChars, "maxChars must be at least 1.");
        _maxTurns = maxTurns;
        _maxChars = maxChars;
    }

    /// <summary>The configured rolling-window size per channel.</summary>
    public int MaxTurns => _maxTurns;

    /// <summary>The configured char-budget cap per channel.</summary>
    public int MaxChars => _maxChars;

    /// <summary>An immutable point-in-time snapshot of the privileged channel.</summary>
    public IReadOnlyList<Turn> Privileged
    {
        get { lock (_gate) { return _privileged.ToArray(); } }
    }

    /// <summary>An immutable point-in-time snapshot of the untrusted channel.</summary>
    public IReadOnlyList<Turn> Untrusted
    {
        get { lock (_gate) { return _untrusted.ToArray(); } }
    }

    public void AppendPrivileged(Turn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        lock (_gate)
        {
            _privileged.Add(turn);
            Trim(_privileged);
        }
    }

    public void AppendUntrusted(Turn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        lock (_gate)
        {
            _untrusted.Add(turn);
            Trim(_untrusted);
        }
    }

    /// <inheritdoc />
    public void ClearConversation()
    {
        lock (_gate)
        {
            _privileged.Clear();
            _untrusted.Clear();
        }
    }

    /// <summary>
    /// Trims oldest whole turns until the channel is at or under the window, stopping only at a
    /// clean user-turn boundary so a <c>tool_use</c>/<c>tool_result</c> pair is never split.
    /// Caller MUST hold <see cref="_gate"/>.
    /// </summary>
    private void Trim(List<Turn> channel)
    {
        if (channel.Count == 0)
            return;

        // (a) over the turn-count cap?
        int desiredRemove = channel.Count > _maxTurns ? channel.Count - _maxTurns : 0;

        // (b) over the size budget? Drop oldest turns until the retained tail fits _maxChars, always keeping
        // at least the most recent turn (the safe-boundary advance below then prevents orphaning a tool_result).
        int total = 0;
        for (int i = 0; i < channel.Count; i++)
            total += EstimateSize(channel[i]);
        if (total > _maxChars)
        {
            int running = total, removeForChars = 0;
            for (int i = 0; i < channel.Count - 1 && running > _maxChars; i++)
            {
                running -= EstimateSize(channel[i]);
                removeForChars = i + 1;
            }
            if (removeForChars > desiredRemove)
                desiredRemove = removeForChars;
        }

        if (desiredRemove <= 0)
            return;

        // Advance the cut to the next safe boundary: a turn that begins a fresh exchange
        // (a user turn whose first block is NOT a dangling tool_result). Scanning forward
        // from the desired cut only ever keeps MORE context, never less, so the most recent
        // user turn and its in-flight exchange are always preserved.
        int cut = desiredRemove;
        while (cut < channel.Count && !IsSafeCutBoundary(channel[cut]))
            cut++;

        // If no safe boundary exists at or after the desired cut (e.g. the whole tail is one
        // long exchange), keep everything rather than orphan a tool_result.
        if (cut >= channel.Count)
            return;

        if (cut > 0)
            channel.RemoveRange(0, cut);
    }

    /// <summary>
    /// True if <paramref name="turn"/> may legally become the new front of the channel: a user turn
    /// that does not open with a <see cref="TurnToolResult"/> (which would be the orphaned half of a
    /// tool_use/tool_result pair). Assistant turns are never a valid front because they may carry the
    /// <c>tool_use</c> half of an exchange whose result follows.
    /// </summary>
    private static bool IsSafeCutBoundary(Turn turn)
    {
        if (!string.Equals(turn.Role, "user", StringComparison.Ordinal))
            return false;
        if (turn.Blocks.Count > 0 && turn.Blocks[0] is TurnToolResult)
            return false;
        return true;
    }

    /// <summary>
    /// Rough character-size of a turn for the size-budget trim. Text/tool-result/tool-input lengths are summed
    /// verbatim; an image is charged a FLAT ~6k chars (≈1.5k tokens) rather than its base64 length, since that
    /// is what the model actually pays for it — counting the raw base64 would wildly over-trim images.
    /// </summary>
    private static int EstimateSize(Turn turn)
    {
        int size = 0;
        foreach (TurnBlock b in turn.Blocks)
        {
            size += b switch
            {
                TurnText t       => t.Text?.Length ?? 0,
                TurnToolResult r => r.Content?.Length ?? 0,
                TurnToolUse u    => SafeRawLen(u.Input),
                TurnThinking th  => th.Text?.Length ?? 0,
                TurnImage        => 6000,
                _                => 0,
            };
        }
        return size;
    }

    private static int SafeRawLen(System.Text.Json.JsonElement input)
    {
        try { return input.GetRawText()?.Length ?? 0; }
        catch { return 0; }
    }
}
