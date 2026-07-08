using System.Collections.Concurrent;
using System.Text.Json;
using Axon.Core;
using ModelContextProtocol.Client;

namespace Axon.Mcp;

// ── McpManager ────────────────────────────────────────────────────────────────
//
// Orchestrates many MCP servers: lazy connect on demand, unified tool enumeration
// with trust-state filtering, pending-approval surfacing, and clean shutdown.
//
// Thread-safety: all mutable state is guarded by _lock (a plain Monitor is sufficient;
// connections are created asynchronously with double-checked locking).

/// <summary>
/// A tool returned by <see cref="McpManager.GetAvailableToolsAsync"/> whose trust state is not
/// <see cref="TrustState.Trusted"/>. The wiring layer uses this to run the consent UX before
/// approving the tool.
/// </summary>
public sealed class PendingApprovalItem
{
    public string ServerName { get; init; } = "";
    public string ToolName { get; init; } = "";
    public string Hash { get; init; } = "";
    public TrustState State { get; init; }

    /// <summary>
    /// Human-readable description of what changed, for the consent dialog.
    /// Empty for <see cref="TrustState.New"/> tools (there is no "old" state to diff against).
    /// </summary>
    public string DiffSummary { get; init; } = "";

    /// <summary>The bridged ITool waiting for approval (available for preview in the consent UI).</summary>
    public ITool Tool { get; init; } = null!;

    /// <summary>The server's raw readOnly annotation hint (UNVERIFIED — for the consent dialog label only).</summary>
    public bool? ReadOnlyHint { get; init; }

    /// <summary>The server's raw destructive annotation hint (UNVERIFIED — for the consent dialog label only).</summary>
    public bool? DestructiveHint { get; init; }

    /// <summary>The tool description the server advertised (shown verbatim in the consent dialog).</summary>
    public string ToolDescription { get; init; } = "";
}

/// <summary>
/// Manages the full lifecycle of all configured MCP servers: config loading, lazy
/// connect-on-demand, tool enumeration with trust-state filtering, pending-approval
/// surfacing, and graceful shutdown with child-process cleanup.
/// </summary>
public sealed class McpManager : IAsyncDisposable
{
    private readonly IMcpTrustStore _trustStore;
    private readonly Func<McpServerEntry, McpServerConnection> _connectionFactory;
    private McpConfig? _config;
    private readonly Dictionary<string, McpServerConnection> _connections = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private bool _disposed;

    /// <summary>
    /// Optional MCP Apps registry. When set, <see cref="GetAvailableToolsAsync"/> passes it to
    /// <see cref="McpToolBridge.CreateBridge"/> so tools with <c>_meta.ui.resourceUri</c> are
    /// automatically registered. Defaults to <see cref="McpAppRegistry.Instance"/> so the app
    /// singleton is populated without extra wiring.
    /// </summary>
    public McpAppRegistry? AppRegistry { get; set; } = McpAppRegistry.Instance;

    /// <summary>Fires when any connected server sends a <c>notifications/tools/list_changed</c> notification.</summary>
    public event EventHandler<string>? ToolListChanged;   // string = server name

    /// <summary>Fires when a connected server crashes (transport closed unexpectedly).</summary>
    public event EventHandler<ServerCrashedEventArgs>? ServerCrashed;

    public McpManager(IMcpTrustStore trustStore)
        : this(trustStore, entry => new McpServerConnection(entry)) { }

    /// <summary>
    /// Internal constructor for testing: inject a connection factory so no real processes are spawned.
    /// </summary>
    internal McpManager(IMcpTrustStore trustStore, Func<McpServerEntry, McpServerConnection> connectionFactory)
    {
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    // ── Config ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Loads (or reloads) mcp.json from <paramref name="path"/> (defaults to
    /// <see cref="McpConfig.DefaultPath"/>).  Does NOT automatically connect any server; call
    /// <see cref="ConnectAsync"/> or <see cref="GetAvailableToolsAsync"/> to lazily connect.
    /// </summary>
    public void LoadConfig(string? path = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var config = McpConfig.Load(path);
        lock (_lock) { _config = config; _configPath = path; }
    }

    // The path mcp.json was loaded from (null = the default). Persisting edits (SetEnabled/AddServers) without
    // an explicit path writes back here, so tests that LoadConfig from a temp file never touch the real mcp.json.
    private string? _configPath;

    /// <summary>
    /// Loads config from a JSON string (for testing or in-process construction). <paramref name="persistPath"/>
    /// (optional) is where later edits (SetEnabled/AddServers) persist — set it to a temp file in tests so they
    /// never write the real %APPDATA% mcp.json.
    /// </summary>
    public void LoadConfigFromJson(string json, string? persistPath = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var config = McpConfig.Parse(json);
        lock (_lock) { _config = config; _configPath = persistPath; }
    }

    /// <summary>The currently loaded server entries (empty until <see cref="LoadConfig"/>).</summary>
    public IReadOnlyList<McpServerEntry> Servers
    {
        get { lock (_lock) { return _config?.Servers ?? Array.Empty<McpServerEntry>(); } }
    }

    /// <summary>Returns the loaded entry for <paramref name="serverName"/>, or null if not present.</summary>
    public McpServerEntry? FindServer(string serverName)
    {
        lock (_lock) { return _config?.Servers.FirstOrDefault(s => s.Name == serverName); }
    }

    /// <summary>
    /// Sets the <c>enabled</c> flag for a server in the in-memory config AND persists mcp.json. When disabling,
    /// the live connection (if any) is torn down. Returns false if the server is not present in config.
    /// </summary>
    public async Task<bool> SetEnabledAsync(string serverName, bool enabled, string? path = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        McpConfig? updated = null;
        bool found = false;
        lock (_lock)
        {
            if (_config is null) return false;
            var list = new List<McpServerEntry>(_config.Servers.Count);
            foreach (var s in _config.Servers)
            {
                if (s.Name == serverName) { list.Add(s with { Enabled = enabled }); found = true; }
                else list.Add(s);
            }
            if (!found) return false;
            updated = McpConfig.FromEntries(list);
            _config = updated;
        }

        // Persist outside the lock (file I/O). Default to the path the config was loaded from.
        updated!.Save(path ?? _configPath);

        // Disabling a connected server tears it down so it stops appearing/listing.
        if (!enabled)
            await DisconnectAsync(serverName).ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// Merges the parsed servers from <paramref name="snippet"/> into the in-memory config (replacing any
    /// same-named entries) AND persists mcp.json. Returns the names that were added/updated.
    /// </summary>
    public IReadOnlyList<string> AddServers(McpConfig snippet, string? path = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(snippet);
        McpConfig merged;
        var names = new List<string>();
        lock (_lock)
        {
            var byName = new Dictionary<string, McpServerEntry>(StringComparer.Ordinal);
            if (_config is not null)
                foreach (var s in _config.Servers) byName[s.Name] = s;
            foreach (var s in snippet.Servers) { byName[s.Name] = s; names.Add(s.Name); }
            merged = McpConfig.FromEntries(byName.Values.ToList());
            _config = merged;
        }
        merged.Save(path ?? _configPath);
        return names;
    }

    // ── Connect / Disconnect ──────────────────────────────────────────────────

    /// <summary>
    /// Lazily connects to the named server (idempotent: subsequent calls on an already-connected
    /// server return immediately).  Throws <see cref="McpConnectionException"/> on failure.
    /// </summary>
    public async Task ConnectAsync(string serverName, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        McpServerConnection connection;
        lock (_lock)
        {
            if (_config is null)
                throw new InvalidOperationException("McpManager: LoadConfig must be called before ConnectAsync.");

            if (!_connections.TryGetValue(serverName, out connection!))
            {
                var entry = _config.Servers.FirstOrDefault(s => s.Name == serverName)
                    ?? throw new KeyNotFoundException($"No MCP server named \"{serverName}\" in mcp.json.");

                if (!entry.Enabled)
                    throw new InvalidOperationException($"MCP server \"{serverName}\" is disabled in mcp.json.");

                connection = _connectionFactory(entry);
                WireEvents(connection);
                _connections[serverName] = connection;
            }
        }

        await connection.ConnectAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Disconnects and disposes the named server connection.  No-op if not connected.
    /// </summary>
    public async Task DisconnectAsync(string serverName)
    {
        McpServerConnection? conn = null;
        lock (_lock)
        {
            if (_connections.TryGetValue(serverName, out conn))
                _connections.Remove(serverName);
        }

        if (conn is not null)
            await conn.DisposeAsync().ConfigureAwait(false);
    }

    // ── Tool enumeration ──────────────────────────────────────────────────────

    /// <summary>
    /// Lazily connects all ENABLED servers (if not already connected), enumerates their tools,
    /// applies trust-state filtering, and returns two lists:
    /// <list type="bullet">
    ///   <item><c>trustedTools</c>: tools whose trust state is <see cref="TrustState.Trusted"/> —
    ///         ready to register with the tool registry.</item>
    ///   <item><c>pending</c>: tools whose state is <see cref="TrustState.New"/> or
    ///         <see cref="TrustState.Changed"/> — the wiring layer must run consent UX and call
    ///         <see cref="ApproveToolAsync"/> before they become available.</item>
    /// </list>
    /// </summary>
    public async Task<(IReadOnlyList<ITool> TrustedTools, IReadOnlyList<PendingApprovalItem> Pending)>
        GetAvailableToolsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_config is null)
            throw new InvalidOperationException("McpManager: LoadConfig must be called before GetAvailableToolsAsync.");

        var trusted = new List<ITool>();
        var pending = new List<PendingApprovalItem>();

        foreach (var entry in _config.Servers)
        {
            if (!entry.Enabled) continue;
            var (t, p) = await CollectServerToolsAsync(entry, ct).ConfigureAwait(false);
            trusted.AddRange(t);
            pending.AddRange(p);
        }

        return (trusted, pending);
    }

    /// <summary>
    /// Same connect/enumerate/trust-filter logic as <see cref="GetAvailableToolsAsync"/>, but SCOPED to a single
    /// server: it never touches any other server's connection or tool list. Used by the wiring layer's
    /// tools/list_changed handling so a notification from one server can no longer trigger a re-enumeration/diff
    /// of every OTHER connected server (that used to flap unrelated servers' tools mid-turn). Returns empty
    /// lists (no throw) when the server is unknown, disabled, or needs interactive OAuth sign-in — matching the
    /// "skip" semantics <see cref="GetAvailableToolsAsync"/> applies per-entry.
    /// </summary>
    public async Task<(IReadOnlyList<ITool> TrustedTools, IReadOnlyList<PendingApprovalItem> Pending)>
        GetAvailableToolsForServerAsync(string serverName, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_config is null)
            throw new InvalidOperationException("McpManager: LoadConfig must be called before GetAvailableToolsForServerAsync.");

        var entry = _config.Servers.FirstOrDefault(s => s.Name == serverName);
        if (entry is null || !entry.Enabled)
            return (Array.Empty<ITool>(), Array.Empty<PendingApprovalItem>());

        return await CollectServerToolsAsync(entry, ct).ConfigureAwait(false);
    }

    /// <summary>The per-entry body shared by <see cref="GetAvailableToolsAsync"/> (looped over every enabled
    /// server) and <see cref="GetAvailableToolsForServerAsync"/> (a single server): connects (idempotent),
    /// lists tools, bridges them, and partitions by trust state. Never touches any OTHER server.</summary>
    private async Task<(IReadOnlyList<ITool> TrustedTools, IReadOnlyList<PendingApprovalItem> Pending)>
        CollectServerToolsAsync(McpServerEntry entry, CancellationToken ct)
    {
        var trusted = new List<ITool>();
        var pending = new List<PendingApprovalItem>();

        // OAuth servers need a BROWSER sign-in, which can't run in this background/startup path.
        // Only auto-connect an OAuth server if a token is already stored (silent refresh-token
        // reconnect); with no token, leave it as NeedsSignIn and skip — the user signs in
        // interactively from Settings (or at add-time). This stops Notion/Google from throwing a
        // doomed connect error (and an unobserved SDK transport-task exception) on every launch.
        bool needsOAuth = entry.AuthKind is McpServerAuthKind.OAuth or McpServerAuthKind.OAuthClientId;
        if (needsOAuth && !DpapiTokenCache.HasTokensFor(entry.Name))
        {
            Core.Logger.Log($"[McpManager] \"{entry.Name}\" needs browser sign-in — connect it from Settings -> MCP.");
            return (trusted, pending);
        }

        try
        {
            await ConnectAsync(entry.Name, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Only the "does NOT SUPPORT dynamic client registration" failure means browser sign-in can
            // never work from a third-party host (→ use the provider's API-key/PAT variant). The DIFFERENT
            // "issue with dynamic client registration / Client ID is not available" message is a transient/
            // persistence problem (now fixed by DpapiClientRegistrationCache) — do NOT mislabel it.
            bool noDcrSupport = ex.Message.Contains("not support dynamic client registration", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("does not support dynamic", StringComparison.OrdinalIgnoreCase);
            string detail = noDcrSupport
                ? ex.Message + " — this provider does not allow browser sign-in from third-party apps; " +
                  "remove this server and add its API-key/personal-access-token variant from the catalog instead."
                : ex.Message;
            Core.Logger.Error($"[McpManager] Could not connect to server \"{entry.Name}\": {detail}");
            return (trusted, pending);
        }

        McpServerConnection? connection;
        lock (_lock) { _connections.TryGetValue(entry.Name, out connection); }
        if (connection is null || !connection.IsConnected) return (trusted, pending);

        IList<McpClientTool> tools;
        try
        {
            tools = await connection.GetToolsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Core.Logger.Error($"[McpManager] Failed to list tools from \"{entry.Name}\": {ex.Message}");
            return (trusted, pending);
        }

        // Invalidate any previously-registered app UI entries for this server so stale
        // resource URIs don't survive a server restart / tools/list_changed re-enumerate.
        AppRegistry?.InvalidateServer(entry.Name);

        // Bridge all tools, then filter by trust state.
        var bridged = McpToolBridge.CreateBridge(entry, connection, tools, AppRegistry);
        var mcpToolsByAxonName = new Dictionary<string, McpClientTool>(StringComparer.Ordinal);
        {
            // Build the same name allocation to correlate bridged ITool back to McpClientTool.
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mcp in tools)
            {
                string n = McpToolBridge.AllocateName(entry.Name, mcp.Name, used);
                mcpToolsByAxonName[n] = mcp;
            }
        }

        foreach (var axonTool in bridged)
        {
            var mcpTool = mcpToolsByAxonName[axonTool.Descriptor.Name];
            string hash = McpTrustHash.Compute(
                mcpTool.Name,
                mcpTool.Description ?? string.Empty,
                axonTool.Descriptor.InputSchema);

            var state = _trustStore.Check(entry.Name, mcpTool.Name, hash);

            if (state == TrustState.Trusted)
            {
                trusted.Add(axonTool);
            }
            else
            {
                string diff = state == TrustState.Changed
                    ? McpTrustHash.DiffSummary(
                        mcpTool.Name,
                        oldDescription: null,   // We don't persist the old description; the hash mismatch is the signal.
                        oldSchema: default,
                        newDescription: mcpTool.Description,
                        newSchema: axonTool.Descriptor.InputSchema)
                    : string.Empty;

                var ann = mcpTool.ProtocolTool.Annotations;
                pending.Add(new PendingApprovalItem
                {
                    ServerName = entry.Name,
                    ToolName = mcpTool.Name,
                    Hash = hash,
                    State = state,
                    DiffSummary = diff,
                    Tool = axonTool,
                    ReadOnlyHint = ann?.ReadOnlyHint,
                    DestructiveHint = ann?.DestructiveHint,
                    ToolDescription = mcpTool.Description ?? string.Empty,
                });
            }
        }

        return (trusted, pending);
    }

    /// <summary>
    /// Approves a pending tool (records the trust hash) so subsequent calls to
    /// <see cref="GetAvailableToolsAsync"/> return it in <c>trustedTools</c>.
    /// </summary>
    public void ApproveToolAsync(string serverName, string toolName, string hash)
    {
        _trustStore.Approve(serverName, toolName, hash);
    }

    /// <summary>
    /// Returns the live <see cref="McpServerConnection"/> for the given server name, or null
    /// when the server is not currently connected.  Used by McpAppsBridge to call resources/read
    /// on the owning server of a UI-bearing tool.
    /// </summary>
    public McpServerConnection? GetConnection(string serverName)
    {
        lock (_lock)
        {
            _connections.TryGetValue(serverName, out var conn);
            return conn?.IsConnected == true ? conn : null;
        }
    }

    /// <summary>Live status of a single server for the Settings list.</summary>
    public McpServerStatus GetStatus(string serverName)
    {
        var entry = FindServer(serverName);
        if (entry is null) return new McpServerStatus(serverName, McpConnState.Unknown, false, 0);
        bool oauth = entry.AuthKind != McpServerAuthKind.None;
        if (!entry.Enabled) return new McpServerStatus(serverName, McpConnState.Disabled, false, 0, oauth);

        McpServerConnection? conn;
        lock (_lock) { _connections.TryGetValue(serverName, out conn); }
        if (conn is null)
        {
            // Not yet connected. For an OAuth server with no persisted token, the honest state is
            // "needs sign-in" — connecting will pop the browser. The token-presence check is offline.
            if (oauth && !DpapiTokenCache.HasTokensFor(serverName))
                return new McpServerStatus(serverName, McpConnState.NeedsSignIn, true, 0, oauth);
            return new McpServerStatus(serverName, McpConnState.NotConnected, true, 0, oauth);
        }

        int toolCount = conn.LastKnownToolCount;
        var state = conn.IsConnected ? McpConnState.Connected : McpConnState.Crashed;
        return new McpServerStatus(serverName, state, true, toolCount, oauth);
    }

    // ── Events ────────────────────────────────────────────────────────────────

    private void WireEvents(McpServerConnection conn)
    {
        conn.ToolListChanged += (_, _) => ToolListChanged?.Invoke(this, conn.Name);
        conn.ServerCrashed += (_, e) => ServerCrashed?.Invoke(this, e);
    }

    // ── IAsyncDisposable ──────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        List<McpServerConnection> conns;
        lock (_lock)
        {
            conns = new List<McpServerConnection>(_connections.Values);
            _connections.Clear();
        }

        // Dispose all connections (kills child processes) concurrently.
        await Task.WhenAll(conns.Select(c => c.DisposeAsync().AsTask())).ConfigureAwait(false);
    }
}

/// <summary>The connection state of one server, for the Settings list.</summary>
public enum McpConnState { Unknown, Disabled, NotConnected, Connected, Crashed, NeedsSignIn }

/// <summary>A snapshot of one server's live status for the Settings UI. <paramref name="IsOAuth"/> drives the Sign-out button.</summary>
public sealed record McpServerStatus(string ServerName, McpConnState State, bool Enabled, int ToolCount, bool IsOAuth = false);
