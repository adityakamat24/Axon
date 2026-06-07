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

    /// <summary>True if untrusted/external content has entered the privileged loop earlier this turn.</summary>
    public static bool ReadUntrustedThisTurn => _readUntrusted.Value;

    /// <summary>Sets the per-turn untrusted-taint flag. Orchestrator-only (reset at turn start; set when untrusted content re-enters).</summary>
    public static void SetReadUntrusted(bool value) => _readUntrusted.Value = value;
}
