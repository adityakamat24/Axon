namespace Axon.Core;

/// <summary>
/// In-memory-ONLY "has a human approved this exact tool at least once this run" ladder for
/// <see cref="IApprovalMemory"/> (W5). Mirrors <see cref="SessionTrust"/> exactly: a restart forgets every
/// grant — this is a convenience for the CURRENT run only, never a standing authorization, and a genuinely
/// mutating tool (see <c>Axon.Mcp.McpToolBridge</c>'s mutating-verb check) is never softened by this memory
/// regardless of prior approvals.
///
/// <para><b>Process-global by nature</b> (mirrors <see cref="SessionTrust"/> / <see cref="ComputerUseKillSwitch"/>):
/// the confirmation gate and the MCP bridge are both singletons in the running app, so a shared
/// <see cref="Instance"/> is exposed — but this is an ordinary instance class (not static-only) so tests can
/// use a fresh, isolated one instead of mutating shared process state.</para>
/// </summary>
public sealed class McpApprovalMemory
{
    /// <summary>The process-wide approval memory the orchestrator writes to and MCP tools read from.</summary>
    public static McpApprovalMemory Instance { get; } = new();

    // Retention bound mirrors SessionTrust.MaxTrustedPairs: a real session realistically approves a handful
    // of distinct MCP tools, but this is still an accumulating store for the whole app run — cap it so an
    // unbounded stream of distinct tool names (e.g. a compromised server minting new tool names) can't grow
    // this without limit. Hitting the cap just means the confirm dialog keeps showing for further-distinct
    // tools — a UX inconvenience, never a safety hole (fail toward MORE confirmation, never less).
    private const int MaxApprovedTools = 200;

    private readonly object _lock = new();
    private readonly HashSet<string> _approved = new(StringComparer.Ordinal);

    /// <summary>Records that <paramref name="toolName"/> was approved by a human this session. Blank input
    /// is ignored (fail toward NOT trusting rather than recording a wildcard entry).</summary>
    public void MarkApproved(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return;
        lock (_lock)
        {
            if (_approved.Count >= MaxApprovedTools && !_approved.Contains(toolName))
                return;
            _approved.Add(toolName);
        }
    }

    /// <summary>True if <paramref name="toolName"/> was approved by a human at least once this session.</summary>
    public bool WasApproved(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return false;
        lock (_lock)
            return _approved.Contains(toolName);
    }

    /// <summary>Revokes every grant — exposed for tests; the process rarely needs this (a restart already
    /// resets the memory).</summary>
    public void Clear()
    {
        lock (_lock)
            _approved.Clear();
    }
}
