using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Axon.Core;
using Axon.Mcp;

namespace Axon;

/// <summary>
/// The App-side coordinator that turns the headless <see cref="McpManager"/> into a live capability: it
/// connects ENABLED servers in the BACKGROUND (never blocking startup), runs the honest consent UX for
/// pending/changed tools, registers ONLY approved (trusted) bridged tools into the <see cref="IToolRegistry"/>
/// AFTER all built-ins (so registration order stays stable), audits every consent decision, and reacts to
/// <c>tools/list_changed</c> by diffing the live set (Replace updated, Remove vanished, route new/changed to
/// consent) and to server crashes by surfacing a status line.
///
/// <para><b>Threading.</b> All <see cref="IToolRegistry"/> mutations (Register/Replace/Remove) and the consent
/// dialog run on the WPF dispatcher — the registry is not safe for concurrent mutation, and the dialog is UI.
/// Connect + tool-list calls happen on background threads (lazy, parallel across servers) so startup is never
/// blocked. The whole class is fail-soft: a server that won't connect or crashes degrades to a status line,
/// never a crash.</para>
///
/// <para><b>Trust.</b> Approve → <see cref="McpManager.ApproveToolAsync"/> (pins the description+schema hash) +
/// register. A CHANGED hash (rug pull) auto-unregisters the live tool and the server re-enters consent. Decline
/// → the server is disabled in mcp.json. Audit action tags mirror the skill lifecycle naming (mcp_consent:*).</para>
/// </summary>
public sealed class McpHost : System.IAsyncDisposable
{
    /// <summary>Audit action tag for the MCP consent lifecycle (mirrors skill_create:* / mcp_consent:*).</summary>
    private const string AuditAction = "mcp_consent";

    private readonly McpManager _manager;
    private readonly IToolRegistry _registry;
    private readonly IAuditLog _audit;

    // Marshals an action onto the UI thread (registry mutations + the consent dialog). Injectable so tests can
    // run it inline (no WPF Dispatcher). In the app this posts to the WPF Dispatcher.
    private readonly System.Func<System.Action, Task> _marshal;

    // Decides Approve(true)/Decline(false) for one server's consent payload. Returns null if the dialog could
    // not be shown (treated as "leave pending", no config change). Injectable so it is fully offline-testable.
    private readonly System.Func<McpConsentWindow.Payload, bool?> _consent;

    // Transient status surface (island status / tray balloon). Never throws.
    private readonly System.Action<string> _status;

    // Axon tool name -> owning server name, for every MCP tool currently registered. Guarded by _regLock:
    // a list_changed notification spawns a background diff (Task.Run) that can run CONCURRENTLY with another
    // server's diff/sync, and a plain collection enumerated on one thread while mutated on another throws
    // "Collection was modified" (intermittent test + live race). Every read/iterate/mutate of _registered AND
    // the paired _registry mutation happens under this lock; the lock is re-entrant (C# lock) so
    // RegisterTrusted/UnregisterTool nested inside a locked diff block are fine, and it is never held across
    // an await (only around synchronous registry edits). Tracking the OWNING server (not just the name) is
    // what lets a list_changed diff for server A find exactly A's registered tools without touching B's.
    private readonly Dictionary<string, string> _registered = new(System.StringComparer.Ordinal);
    private readonly object _regLock = new();

    // Serializes consent re-entry so two list_changed notifications can't both pop a dialog at once.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Serializes sync/diff passes PER SERVER: a startup sync and a list_changed diff for the SAME server may
    // otherwise interleave (observed as "Collection was modified" under the inline test marshal; a lost-update
    // hazard in production), but two DIFFERENT servers' passes must NOT block each other — that would leave one
    // server's list_changed notification stalling an unrelated server's tools mid-turn, which is exactly the
    // flapping this per-server scoping exists to prevent. Lazily created; lock order is always the server gate
    // → _gate (RunConsentAsync), never the reverse.
    private readonly Dictionary<string, SemaphoreSlim> _serverGates = new(System.StringComparer.Ordinal);
    private readonly object _serverGatesLock = new();

    private SemaphoreSlim GetServerGate(string serverName)
    {
        lock (_serverGatesLock)
        {
            if (!_serverGates.TryGetValue(serverName, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _serverGates[serverName] = gate;
            }
            return gate;
        }
    }

    private bool _disposed;

    /// <summary>Production ctor: marshals registry mutations + the consent dialog onto the WPF dispatcher.</summary>
    public McpHost(
        McpManager manager,
        IToolRegistry registry,
        IAuditLog audit,
        Dispatcher dispatcher,
        System.Func<McpConsentWindow.Payload, bool?> consent,
        System.Action<string> status)
        : this(manager, registry, audit,
               marshal: a => (dispatcher ?? throw new System.ArgumentNullException(nameof(dispatcher)))
                   .InvokeAsync(a).Task,
               consent, status)
    { }

    /// <summary>Test ctor: inject the UI-marshal (run inline) so the consent/registration flow is offline-testable.</summary>
    internal McpHost(
        McpManager manager,
        IToolRegistry registry,
        IAuditLog audit,
        System.Func<System.Action, Task> marshal,
        System.Func<McpConsentWindow.Payload, bool?> consent,
        System.Action<string> status)
    {
        _manager = manager ?? throw new System.ArgumentNullException(nameof(manager));
        _registry = registry ?? throw new System.ArgumentNullException(nameof(registry));
        _audit = audit ?? throw new System.ArgumentNullException(nameof(audit));
        _marshal = marshal ?? throw new System.ArgumentNullException(nameof(marshal));
        _consent = consent ?? throw new System.ArgumentNullException(nameof(consent));
        _status = status ?? (_ => { });

        _manager.ToolListChanged += OnToolListChanged;
        _manager.ServerCrashed += OnServerCrashed;
    }

    /// <summary>
    /// Connects all enabled servers + runs consent + registers trusted tools, on a BACKGROUND task so startup
    /// is never blocked. Each server's failure is isolated (logged + status line); one bad server never stops
    /// the others. Safe to call once after composition completes.
    /// </summary>
    public void StartInBackground()
    {
        _ = Task.Run(async () =>
        {
            try { await SyncAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (System.Exception ex) { Logger.Error($"[Mcp] startup sync failed: {ex.Message}"); }
        });
    }

    /// <summary>
    /// Connects every enabled server, enumerates its tools, registers the trusted ones (one batch per server),
    /// and runs consent for the pending/changed ones. Idempotent: a tool already registered with an unchanged
    /// hash is left in place. Used by startup and Reconnect (list_changed uses the narrower
    /// <see cref="DiffServerAsync"/> instead — see its remarks).
    ///
    /// <para><b>Deterministic registration order.</b> Every enabled server's connect+enumerate (the slow, I/O
    /// part — spawning a process, an SDK handshake, a tools/list round-trip) is kicked off CONCURRENTLY, so one
    /// server's cold start never delays the others from even connecting. But the CHEAP commit step — actually
    /// writing trusted tools into the <see cref="IToolRegistry"/> — is applied strictly in mcp.json's declared
    /// order: this method awaits (and only then commits) server 0's fetch, then server 1's, and so on. A
    /// startup where server B's connect happens to resolve before server A's therefore still ends up with A's
    /// tools ahead of B's in the registry, exactly as a run where A resolved first would — the final order is a
    /// function of config order alone, never of which server's process happened to answer first. That is what
    /// keeps the tools+system prompt prefix — and therefore the prompt cache — byte-stable ACROSS sessions, not
    /// just within one.</para>
    /// </summary>
    public async Task SyncAsync(CancellationToken ct = default)
    {
        if (_disposed) return;

        // Config declaration order, snapshotted once so a concurrent config edit mid-sync can't reorder us.
        var serverNames = _manager.Servers.Where(s => s.Enabled).Select(s => s.Name).ToList();

        // Kick off every server's fetch (connect + enumerate) CONCURRENTLY right away...
        var fetches = serverNames.Select(name => FetchServerAsync(name, ct)).ToList();

        // ...but commit (register + consent) each one strictly in that same order, regardless of which fetch
        // actually finishes first.
        for (int i = 0; i < serverNames.Count; i++)
            await CommitServerAsync(serverNames[i], fetches[i], ct).ConfigureAwait(false);
    }

    /// <summary>Connects (idempotent) and enumerates exactly ONE server's tools. Never touches any other
    /// server. Errors are caught and logged; the caller sees a null result, not an exception.</summary>
    private async Task<(IReadOnlyList<ITool> Trusted, IReadOnlyList<PendingApprovalItem> Pending)?> FetchServerAsync(
        string serverName, CancellationToken ct)
    {
        try
        {
            return await _manager.GetAvailableToolsForServerAsync(serverName, ct).ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            Logger.Error($"[Mcp] could not enumerate tools for '{serverName}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Awaits one server's already-in-flight fetch and applies its result (unregister-vanished, register-
    /// trusted-as-one-batch, route pending through consent) — never touching any other server. Serialized per
    /// server (via a lazily-created per-name gate) so a startup commit and a list_changed diff for the SAME
    /// server can't interleave, while two DIFFERENT servers' commits run independently and never block each
    /// other (only <see cref="SyncAsync"/>'s own sequential await loop orders sibling commits).
    /// </summary>
    private async Task CommitServerAsync(
        string serverName,
        Task<(IReadOnlyList<ITool> Trusted, IReadOnlyList<PendingApprovalItem> Pending)?> fetch,
        CancellationToken ct)
    {
        if (_disposed) return;

        var gate = GetServerGate(serverName);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await fetch.ConfigureAwait(false);
            if (result is null) return; // fetch failed — already logged by FetchServerAsync
            var (trusted, pending) = result.Value;

            // The set of tool names THIS server now exposes (trusted + pending) — used below to unregister
            // anything that vanished from it (a no-op the first time a server is synced: nothing is registered
            // for it yet).
            var liveNames = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (var t in trusted) liveNames.Add(t.Descriptor.Name);
            foreach (var p in pending) liveNames.Add(p.Tool.Descriptor.Name);

            await _marshal(() =>
            {
                // Remove any previously-registered tool OWNED BY THIS SERVER that vanished from it. Scoped to
                // this server's own entries only — a sibling server's tools are never inspected, let alone
                // touched, by this pass.
                string[] ownSnapshot;
                lock (_regLock)
                    ownSnapshot = _registered.Where(kv => kv.Value == serverName).Select(kv => kv.Key).ToArray();
                foreach (var name in ownSnapshot)
                    if (!liveNames.Contains(name))
                        UnregisterTool(name, "vanished from its server (list_changed)");

                // Register this server's trusted tools as ONE batch.
                RegisterTrusted(serverName, trusted);
            }).ConfigureAwait(false);

            // Route NEW/CHANGED tools through consent (there is only ever one group: this server's).
            foreach (var group in pending.GroupBy(p => p.ServerName, System.StringComparer.Ordinal))
                await RunConsentAsync(group.Key, group.ToList(), ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    // ── Registration ────────────────────────────────────────────────────────────

    private void RegisterTrusted(string serverName, IReadOnlyList<ITool> trusted)
    {
        lock (_regLock)
        {
            foreach (var tool in trusted)
            {
                string name = tool.Descriptor.Name;
                try
                {
                    // Replace is idempotent: appends if absent, swaps in place at the existing slot otherwise
                    // (preserving registration order = prompt-cache stability). So a re-sync never duplicates.
                    _registry.Replace(tool);
                    if (!_registered.ContainsKey(name))
                    {
                        _registered[name] = serverName;
                        Logger.Log($"[Mcp] registered tool {name}");
                    }
                }
                catch (System.Exception ex)
                {
                    Logger.Error($"[Mcp] could not register {name}: {ex.Message}");
                }
            }
        }
    }

    // ── Consent ─────────────────────────────────────────────────────────────────

    private async Task RunConsentAsync(string serverName, IReadOnlyList<PendingApprovalItem> items, CancellationToken ct)
    {
        if (items.Count == 0) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A CHANGED tool was already de-registered when its hash stopped matching (it's pending now); make
            // sure the live registry no longer carries it while it awaits re-consent.
            await _marshal(() =>
            {
                foreach (var it in items.Where(i => i.State == TrustState.Changed))
                    UnregisterTool(it.Tool.Descriptor.Name, $"changed (rug-pull guard) — awaiting re-consent");
            }).ConfigureAwait(false);

            bool anyChanged = items.Any(i => i.State == TrustState.Changed);
            var entry = _manager.FindServer(serverName);
            string launch = entry is not null ? McpServerDescribe.LaunchLine(entry) : "(server not in config)";

            var rows = items.Select(i => new McpConsentWindow.ToolRow(
                Name: i.ToolName,
                Description: i.ToolDescription,
                HintLabel: McpConsentWindow.HintLabel(i.ReadOnlyHint, i.DestructiveHint),
                Changed: i.State == TrustState.Changed,
                DiffSummary: i.DiffSummary)).ToList();

            var payload = new McpConsentWindow.Payload(serverName, launch, rows, anyChanged);

            await _audit.AppendAsync(
                AuditAction + ":awaiting_approval", $"server={serverName}", Sha(launch),
                $"MCP server '{serverName}' ({items.Count} tool(s)) awaiting approval", ct).ConfigureAwait(false);

            bool? decision = null;
            await _marshal(() => { decision = _consent(payload); }).ConfigureAwait(false);

            if (decision == true)
            {
                // Approve every tool: pin its hash, then register the bridged tool.
                await _marshal(() =>
                {
                    foreach (var it in items)
                    {
                        _manager.ApproveToolAsync(it.ServerName, it.ToolName, it.Hash);
                        try { _registry.Replace(it.Tool); _registered[it.Tool.Descriptor.Name] = it.ServerName; }
                        catch (System.Exception ex) { Logger.Error($"[Mcp] register after approve failed for {it.Tool.Descriptor.Name}: {ex.Message}"); }
                    }
                }).ConfigureAwait(false);
                await _audit.AppendAsync(
                    AuditAction + ":approved", $"server={serverName}", Sha(launch),
                    $"user approved MCP server '{serverName}' ({items.Count} tool(s))", ct).ConfigureAwait(false);
                _status($"MCP: {serverName} approved ({items.Count} tool(s))");
                Logger.Log($"[Mcp] {serverName} approved — {items.Count} tool(s) registered + pinned");
            }
            else if (decision == false)
            {
                // Decline: disable the server in config (tears down the connection too).
                await _manager.SetEnabledAsync(serverName, enabled: false).ConfigureAwait(false);
                await _audit.AppendAsync(
                    AuditAction + ":declined", $"server={serverName}", Sha(launch),
                    $"user declined MCP server '{serverName}' — disabled in mcp.json", ct).ConfigureAwait(false);
                _status($"MCP: {serverName} declined — disabled");
                Logger.Log($"[Mcp] {serverName} declined — disabled in mcp.json");
            }
            else
            {
                // Could not show the dialog (no UI / app closing): leave pending; nothing registered, no config change.
                Logger.Log($"[Mcp] {serverName} consent deferred (no dialog shown)");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void UnregisterTool(string name, string reason)
    {
        lock (_regLock)
        {
            if (_registered.Remove(name))
            {
                _registry.Remove(name);
                Logger.Log($"[Mcp] un-registered tool {name} — {reason}");
            }
        }
    }

    // ── tools/list_changed ────────────────────────────────────────────────────────

    private void OnToolListChanged(object? sender, string serverName)
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            try { await DiffServerAsync(serverName, CancellationToken.None).ConfigureAwait(false); }
            catch (System.Exception ex) { Logger.Error($"[Mcp] list_changed handling failed for {serverName}: {ex.Message}"); }
        });
    }

    /// <summary>
    /// Reconciles the registry after a tools/list_changed notification — SCOPED to exactly the server that
    /// fired it: trusted-and-still-present tools of THAT server are Replaced in place (picks up an unchanged
    /// re-list), tools that VANISHED from THAT server are Removed, and its NEW/CHANGED tools are routed through
    /// consent. A notification from server A never re-enumerates, diffs, or so much as reads server B's tools —
    /// unrelated servers can no longer flap mid-turn because one of their siblings re-listed. Logs every
    /// transition. (Internal so the offline list_changed-diffing test can drive it without a real notification.)
    /// </summary>
    internal Task DiffServerAsync(string serverName, CancellationToken ct) =>
        CommitServerAsync(serverName, FetchServerAsync(serverName, ct), ct);

    /// <summary>
    /// Fires when a connected server crashes. The event arg is the server name.
    /// Subscribers (e.g. McpAppsBridge) use this to invalidate cached resources.
    /// </summary>
    public event System.Action<string>? ServerCrashed;

    private void OnServerCrashed(object? sender, ServerCrashedEventArgs e)
    {
        // Surface the crash as a status line + log the stderr tail for diagnosis. The crashed server's tools
        // stay registered but a call into them returns an error result (the connection is marked not-connected),
        // and the model recovers — far safer than racing to map tool names back to servers and removing the
        // wrong ones. The Settings list shows the server as "crashed"; [Reconnect] re-syncs from scratch.
        Logger.Error($"[Mcp] server '{e.ServerName}' stopped unexpectedly. stderr tail:\n{e.StderrTail}");
        _status($"MCP: {e.ServerName} stopped unexpectedly — reconnect from Settings");
        ServerCrashed?.Invoke(e.ServerName);
    }

    // ── Settings operations ────────────────────────────────────────────────────────

    /// <summary>Reconnect a server (used by the Settings [Reconnect] button): connect + re-sync trusted/pending.</summary>
    public async Task ReconnectAsync(string serverName, CancellationToken ct = default)
    {
        try
        {
            await _manager.DisconnectAsync(serverName).ConfigureAwait(false);
            await _manager.ConnectAsync(serverName, ct).ConfigureAwait(false);
            await DiffServerAsync(serverName, ct).ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            Logger.Error($"[Mcp] reconnect '{serverName}' failed: {ex.Message}");
            _status($"MCP: {serverName} could not connect");
        }
    }

    public McpServerStatus GetStatus(string serverName) => _manager.GetStatus(serverName);

    /// <summary>
    /// Returns the live <see cref="McpServerConnection"/> for a server by name (for McpAppsBridge
    /// resources/read calls). Returns null when the server is not connected.
    /// </summary>
    public Axon.Mcp.McpServerConnection? GetConnection(string serverName) =>
        _manager.GetConnection(serverName);

    /// <summary>
    /// Sign out of an OAuth server (Settings [Sign out]): deletes the DPAPI-sealed token file and tears down the
    /// live connection so the next connect re-runs the browser flow. No-op (returns false) for a server with no token.
    /// </summary>
    public async Task<bool> SignOutAsync(string serverName, CancellationToken ct = default)
    {
        bool removed = Axon.Mcp.DpapiTokenCache.DeleteTokensFor(serverName);
        await _manager.DisconnectAsync(serverName).ConfigureAwait(false);
        await _audit.AppendAsync(
            AuditAction + ":signed_out", $"server={serverName}", Sha(serverName),
            $"user signed out of MCP server '{serverName}'", ct).ConfigureAwait(false);
        Logger.Log($"[Mcp] {serverName} signed out — token {(removed ? "deleted" : "not present")}, connection torn down");
        _status($"MCP: {serverName} signed out");
        return removed;
    }

    /// <summary>The catalog entry whose pick pre-fills the add flow (exposed so Settings can browse the built-in list).</summary>
    public IReadOnlyList<Axon.Mcp.McpCatalogEntry> Catalog => Axon.Mcp.McpCatalog.Entries;

    /// <summary>
    /// Add a catalog server (Settings → Add from catalog): builds the validated entry from the pick + the user's
    /// credential (if any), merges it into mcp.json, then dry-run connects (which runs consent / the browser flow).
    /// <paramref name="userBaseUrl"/> is required for entries with <see cref="Axon.Mcp.McpCatalogEntry.UrlPrompt"/> set.
    /// </summary>
    public async Task AddFromCatalogAsync(
        Axon.Mcp.McpCatalogEntry entry,
        string? apiKey = null,
        string? oauthClientId = null,
        string? oauthClientSecret = null,
        string? userBaseUrl = null,
        CancellationToken ct = default)
    {
        var serverEntry = Axon.Mcp.McpCatalog.ToServerEntry(entry, apiKey, oauthClientId, oauthClientSecret, userBaseUrl);
        var config = Axon.Mcp.McpConfig.FromEntries(new[] { serverEntry });
        _manager.AddServers(config);
        await ReconnectAsync(serverEntry.Name, ct).ConfigureAwait(false);
    }

    public IReadOnlyList<McpServerEntry> Servers => _manager.Servers;

    /// <summary>Enable/disable a server (Settings toggle). Disabling tears down the connection + removes its tools.</summary>
    public async Task SetEnabledAsync(string serverName, bool enabled, CancellationToken ct = default)
    {
        await _manager.SetEnabledAsync(serverName, enabled).ConfigureAwait(false);
        if (enabled)
            await ReconnectAsync(serverName, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Add (or update) servers from a validated config snippet (Settings [Add server]) — merges into mcp.json
    /// and reloads. Returns the added/updated server names so the caller can dry-run connect them.
    /// </summary>
    public IReadOnlyList<string> AddViaConfig(McpConfig snippet, string? path = null) =>
        _manager.AddServers(snippet, path);

    /// <summary>Remove a server entirely from mcp.json (Settings [Remove]). Disconnects + removes its tools.</summary>
    public async Task RemoveAsync(string serverName, string? path = null, CancellationToken ct = default)
    {
        await _manager.DisconnectAsync(serverName).ConfigureAwait(false);
        var remaining = _manager.Servers.Where(s => s.Name != serverName).ToList();
        McpConfig.FromEntries(remaining).Save(path);
        _manager.LoadConfig(path);
    }

    private static string Sha(string s)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        return System.Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _manager.ToolListChanged -= OnToolListChanged;
        _manager.ServerCrashed -= OnServerCrashed;
        _gate.Dispose();
        lock (_serverGatesLock)
        {
            foreach (var gate in _serverGates.Values) gate.Dispose();
            _serverGates.Clear();
        }
        await _manager.DisposeAsync().ConfigureAwait(false);
    }
}
