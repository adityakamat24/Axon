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
}
