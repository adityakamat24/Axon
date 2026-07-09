namespace Axon.Core;

/// <summary>
/// Ambient, per-turn state that flows to tools WITHOUT changing the <see cref="ITool"/> signature (via
/// <see cref="System.Threading.AsyncLocal{T}"/>, which propagates from the orchestrator down into the tool's
/// <c>ExecuteAsync</c> on the same async flow).
///
/// <para>Currently just the UNTRUSTED-TAINT flag: the orchestrator sets it once a tool result carrying
/// untrusted content (a web page, file body, clipboard, …) has been distilled back into the privileged loop
/// THIS turn. A dangerous, model-authored action — chiefly <c>run_powershell</c> — reads it to warn the user
/// that the script may have been influenced by external content (the prompt-injection-laundering concern from
/// the §12 review). It is reset at the start of every turn; turns run one-at-a-time so there is no cross-turn
/// bleed (and the reset guards against any lingering flow value).</para>
/// </summary>
public static class TurnContext
{
    private static readonly System.Threading.AsyncLocal<bool> _readUntrusted = new();
    private static readonly System.Threading.AsyncLocal<bool> _seedUntrusted = new();

    // ── C3c: turn-scoped batch approval for repeated confirmable-tool calls ─────────────────────────────
    //
    // AsyncLocal, exactly like the taint flag above — and PUSHED THE SAME WAY: a mutation made INSIDE a
    // nested async call (the per-tool gate pipeline) does NOT flow back out to the orchestrator's own loop
    // once that call returns — .NET's ExecutionContext is captured at each await point in the CALLER, so a
    // callee's AsyncLocal writes are visible only within the callee's own continuation chain. This is
    // exactly why ReadUntrustedThisTurn is re-asserted via SetReadUntrusted before EVERY tool call rather
    // than trusted to persist on its own — SetBatchTrustedTools follows the identical discipline: the
    // orchestrator keeps the authoritative set as a local variable and re-pushes a snapshot here before
    // every call, folding in any fresh grant the previous call reported back through GateOutcome. The
    // confirm dialog's UI thread never writes here directly either way (a write from a foreign
    // Dispatcher.Invoke callback would not flow back into the awaiting orchestrator's context) — the UI
    // only flips a plain bool on the mutable box carried in ConfirmationRequest.RememberChoice, which the
    // orchestrator reads back (safely — Task completion is a memory barrier) on its own flow.
    private static readonly System.Threading.AsyncLocal<HashSet<string>?> _batchTrustedTools = new();

    /// <summary>True if untrusted/external content has entered the privileged loop earlier this turn.</summary>
    public static bool ReadUntrustedThisTurn => _readUntrusted.Value;

    /// <summary>Sets the per-turn untrusted-taint flag. Orchestrator-only (reset at turn start; set when untrusted content re-enters).</summary>
    public static void SetReadUntrusted(bool value) => _readUntrusted.Value = value;

    /// <summary>
    /// Marks the turn that is ABOUT to start as untrusted-tainted from origin (e.g. a chip on a board built from
    /// web/news data). MUST be called before the first await on the path that runs the turn, so the value flows
    /// down the async context into the orchestrator. The orchestrator consumes it once at turn start via
    /// <see cref="ConsumeUntrustedSeed"/> — so a dangerous action that turn surfaces the external-influence banner
    /// even if no tool reads untrusted content. The orchestrator's per-turn reset still owns the live flag.
    /// </summary>
    public static void SeedUntrustedForNextTurn() => _seedUntrusted.Value = true;

    /// <summary>
    /// Reads and CLEARS the origin-taint seed (orchestrator-only, called once at turn start). Returns true when the
    /// turn was seeded untrusted; clearing prevents the seed from bleeding into any later turn on the same flow.
    /// </summary>
    public static bool ConsumeUntrustedSeed()
    {
        bool seeded = _seedUntrusted.Value;
        _seedUntrusted.Value = false;
        return seeded;
    }

    /// <summary>True if <paramref name="toolName"/> was already batch-approved earlier THIS turn.</summary>
    public static bool IsToolTrustedForTurn(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && _batchTrustedTools.Value?.Contains(toolName) == true;

    /// <summary>
    /// Orchestrator-only: pushes a fresh SNAPSHOT of this turn's batch-approved tool names down the async
    /// flow. Called before every per-tool gate call (mirroring <see cref="SetReadUntrusted"/>) so a grant
    /// folded in after a PREVIOUS call (via <c>GateOutcome.BatchTrustGranted</c>) is visible to the NEXT
    /// one. An empty set is stored as <c>null</c> (equivalent — <see cref="IsToolTrustedForTurn"/> treats
    /// both as "nothing trusted").
    /// </summary>
    public static void SetBatchTrustedTools(IReadOnlyCollection<string> tools) =>
        _batchTrustedTools.Value = tools.Count == 0 ? null : new HashSet<string>(tools, StringComparer.Ordinal);

    /// <summary>Clears every turn-scoped batch grant. Orchestrator-only: called once at the start of every
    /// turn (the ONLY reset point — never spans turns), mirroring the taint flag's per-turn reset.</summary>
    public static void ResetBatchTrustForNewTurn() => _batchTrustedTools.Value = null;
}
