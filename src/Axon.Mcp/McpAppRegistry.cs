using System.Collections.Concurrent;

namespace Axon.Mcp;

// ── McpAppRegistry ─────────────────────────────────────────────────────────────
//
// A lightweight, additive registry that maps (serverId, toolName) → MCP Apps UI
// resource URI.  Populated when tools/list results are processed by McpToolBridge;
// queried by McpAppsBridge when a tool result arrives to decide whether to surface
// an interactive app on the canvas.
//
// Thread-safety: ConcurrentDictionary (multiple background threads may register
// tools from different servers at the same time).
//
// The spec key path is _meta.ui.resourceUri (SEP-1865, 2026-01-26).  Zero behaviour
// change for tools that don't carry the key.

/// <summary>
/// Registration entry for one UI-bearing MCP tool.
/// </summary>
/// <param name="ServerId">The server name as configured in mcp.json.</param>
/// <param name="ToolName">The raw MCP tool name (NOT the Axon-bridged name).</param>
/// <param name="AxonToolName">The Axon-bridged tool name (e.g. mcp_server_tool).</param>
/// <param name="ResourceUri">The <c>ui://</c> resource URI declared in <c>_meta.ui.resourceUri</c>.</param>
public sealed record McpAppEntry(
    string ServerId,
    string ToolName,
    string AxonToolName,
    string ResourceUri);

/// <summary>
/// Singleton (per app) registry of MCP tools that declare an interactive UI via
/// <c>_meta.ui.resourceUri</c> (SEP-1865 / MCP Apps extension, 2026-01-26).
/// All methods are thread-safe.
/// </summary>
public sealed class McpAppRegistry
{
    // Key: "serverId\0toolName" (raw MCP names, invariant)
    private readonly ConcurrentDictionary<string, McpAppEntry> _entries =
        new(StringComparer.Ordinal);

    // Also index by Axon tool name for fast look-up at tool-result time.
    private readonly ConcurrentDictionary<string, McpAppEntry> _byAxonName =
        new(StringComparer.Ordinal);

    private static readonly McpAppRegistry _instance = new();

    /// <summary>The process-singleton registry instance.</summary>
    public static McpAppRegistry Instance => _instance;

    // Internal ctor so tests can create isolated instances.
    internal McpAppRegistry() { }

    // ── Registration ──────────────────────────────────────────────────────────

    /// <summary>
    /// Registers a UI-bearing tool. Idempotent: re-registering the same key overwrites silently.
    /// Only called from McpToolBridge when a tool carries a non-empty <c>_meta.ui.resourceUri</c>.
    /// </summary>
    public void Register(McpAppEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string key = MakeKey(entry.ServerId, entry.ToolName);
        _entries[key] = entry;
        _byAxonName[entry.AxonToolName] = entry;
    }

    /// <summary>
    /// Removes all entries belonging to the given server (called on server restart / disconnect so
    /// stale resource URIs don't survive a server that no longer advertises them).
    /// </summary>
    public void InvalidateServer(string serverId)
    {
        foreach (var kv in _entries)
        {
            if (kv.Value.ServerId == serverId)
            {
                _entries.TryRemove(kv.Key, out _);
                _byAxonName.TryRemove(kv.Value.AxonToolName, out _);
            }
        }
    }

    // ── Look-up ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the <see cref="McpAppEntry"/> for the given Axon tool name, or null when the tool
    /// has no UI (the common, zero-cost case).
    /// </summary>
    public McpAppEntry? FindByAxonToolName(string axonToolName) =>
        _byAxonName.TryGetValue(axonToolName, out var e) ? e : null;

    /// <summary>
    /// Returns the <see cref="McpAppEntry"/> for the given raw MCP (server, toolName) pair, or
    /// null when no UI is declared.
    /// </summary>
    public McpAppEntry? Find(string serverId, string toolName) =>
        _entries.TryGetValue(MakeKey(serverId, toolName), out var e) ? e : null;

    /// <summary>All currently registered entries (snapshot, for diagnostics).</summary>
    public IReadOnlyList<McpAppEntry> All() => _entries.Values.ToList();

    private static string MakeKey(string serverId, string toolName) =>
        serverId + "\0" + toolName;
}
