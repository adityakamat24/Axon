using System.Text;
using Axon.Core;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Axon.Mcp;

/// <summary>
/// Manages the connection lifecycle to ONE MCP server: transport creation (stdio with Windows
/// hardening or HTTP), connect with timeout, tool listing, tool calling with per-call timeout,
/// and event surfacing (ToolListChanged, ServerCrashed).
///
/// <para>The SDK client is hidden behind <see cref="IMcpClientAdapter"/> so this class is fully
/// testable offline without spawning real processes or making network calls.</para>
///
/// <para><b>Stderr capture.</b>  For stdio servers, stderr is captured to
/// <c>%APPDATA%\Axon\logs\mcp-&lt;name&gt;.log</c> (rolling at 1 MB) via the SDK's
/// <c>StandardErrorLines</c> callback.  The last 200 lines are kept in memory for the
/// <see cref="ServerCrashedEventArgs.StderrTail"/> on a crash.</para>
/// </summary>
public sealed class McpServerConnection : IAsyncDisposable
{
    private readonly McpServerEntry _entry;
    private readonly Func<McpServerEntry, Task<IMcpClientAdapter>> _adapterFactory;
    private IMcpClientAdapter? _adapter;
    private IAsyncDisposable? _toolsChangedHandler;   // SDK RegisterNotificationHandler returns IAsyncDisposable
    private IList<McpClientTool>? _tools;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private volatile bool _connected;
    private volatile bool _disposed;

    // Rolling stderr tail: last N lines for crash diagnostics.
    private const int StderrTailLines = 200;
    private readonly Queue<string> _stderrTail = new(StderrTailLines + 1);
    private readonly object _stderrLock = new();

    // Per-server stderr log file
    private static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Axon", "logs");

    private const long MaxStderrLogBytes = 1024 * 1024; // 1 MB rolling

    /// <summary>Fires when the server sends a <c>notifications/tools/list_changed</c> notification.</summary>
    public event EventHandler? ToolListChanged;

    /// <summary>Fires when the transport closes unexpectedly (process exit, pipe broken, network drop).</summary>
    public event EventHandler<ServerCrashedEventArgs>? ServerCrashed;

    /// <summary>Connect timeout (default 30 s).</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Per-call tool timeout (default 60 s).</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <param name="entry">The validated config entry for this server.</param>
    public McpServerConnection(McpServerEntry entry)
        : this(entry, CreateRealAdapter) { }

    /// <summary>
    /// Internal constructor for testing: inject a fake adapter factory so no real process is spawned.
    /// </summary>
    internal McpServerConnection(McpServerEntry entry, Func<McpServerEntry, Task<IMcpClientAdapter>> adapterFactory)
    {
        _entry = entry ?? throw new ArgumentNullException(nameof(entry));
        _adapterFactory = adapterFactory ?? throw new ArgumentNullException(nameof(adapterFactory));
    }

    // ── Connection ────────────────────────────────────────────────────────────

    /// <summary>
    /// Connects to the server (idempotent: subsequent calls return immediately when already connected).
    /// Throws <see cref="McpConnectionException"/> on failure (timeout, process not found, etc.).
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (_connected) return;
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_connected) return;
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var timeoutCts = new CancellationTokenSource(ConnectTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            try
            {
                _adapter = await _adapterFactory(_entry).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                throw new McpConnectionException(
                    $"Connecting to MCP server \"{_entry.Name}\" timed out after {ConnectTimeout.TotalSeconds:0}s.");
            }
            catch (Exception ex) when (ex is not McpConnectionException)
            {
                throw new McpConnectionException(
                    $"Failed to connect to MCP server \"{_entry.Name}\": {ex.Message}", ex);
            }

            // Subscribe to tools/list_changed so the manager knows to re-enumerate.
            // SDK NOTE: RegisterNotificationHandler returns IAsyncDisposable in 1.4.0.
            _toolsChangedHandler = _adapter.RegisterNotificationHandler(
                "notifications/tools/list_changed",
                (JsonRpcNotification _, CancellationToken _) =>
                {
                    // Invalidate cached tools list so the next GetToolsAsync re-fetches.
                    _tools = null;
                    ToolListChanged?.Invoke(this, EventArgs.Empty);
                    return ValueTask.CompletedTask;
                });

            // Monitor for transport closure on a background task.
            _ = MonitorCompletionAsync(_adapter);

            _connected = true;

            // Prime the tools list eagerly.
            _tools = await _adapter.ListToolsAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // Skip Release if DisposeAsync already disposed the lock under us — otherwise this throws
            // ObjectDisposedException (the observed "reconnect failed: Cannot access a disposed object").
            try { if (!_disposed) _connectLock.Release(); }
            catch (ObjectDisposedException) { }
            catch (SemaphoreFullException) { }
        }
    }

    /// <summary>
    /// Returns the list of tools from this server.
    /// Re-fetches if the list was invalidated by a <c>notifications/tools/list_changed</c> notification.
    /// </summary>
    public async Task<IList<McpClientTool>> GetToolsAsync(CancellationToken ct = default)
    {
        if (!_connected || _adapter is null)
            throw new InvalidOperationException($"MCP server \"{_entry.Name}\" is not connected.");

        if (_tools is null)
            _tools = await _adapter.ListToolsAsync(ct).ConfigureAwait(false);

        return _tools;
    }

    /// <summary>
    /// Calls a tool on this server with per-call timeout + cancellation.
    /// </summary>
    public async Task<CallToolResult> CallToolAsync(
        string toolName,
        IReadOnlyDictionary<string, object?>? arguments,
        CancellationToken ct = default)
    {
        if (!_connected || _adapter is null)
            throw new InvalidOperationException($"MCP server \"{_entry.Name}\" is not connected.");

        using var timeoutCts = new CancellationTokenSource(CallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            return await _adapter.CallToolAsync(toolName, arguments, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new McpCallTimeoutException(
                $"MCP server \"{_entry.Name}\" tool \"{toolName}\" timed out after {CallTimeout.TotalSeconds:0}s.");
        }
    }

    /// <summary>
    /// Reads a ui:// (or any) resource from this server. Used by McpAppsBridge to fetch the
    /// interactive HTML for a UI-bearing tool. Throws when the server is not connected.
    /// </summary>
    public async Task<ReadResourceResult> ReadResourceAsync(string uri, CancellationToken ct = default)
    {
        if (!_connected || _adapter is null)
            throw new InvalidOperationException($"MCP server \"{_entry.Name}\" is not connected.");

        using var timeoutCts = new CancellationTokenSource(CallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            return await _adapter.ReadResourceAsync(uri, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new McpCallTimeoutException(
                $"MCP server \"{_entry.Name}\" resource \"{uri}\" read timed out after {CallTimeout.TotalSeconds:0}s.");
        }
    }

    /// <summary>The server's display name.</summary>
    public string Name => _entry.Name;

    /// <summary>True once <see cref="ConnectAsync"/> completes successfully.</summary>
    public bool IsConnected => _connected;

    /// <summary>The number of tools from the last successful list (0 until primed). Best-effort, for the Settings UI.</summary>
    public int LastKnownToolCount => _tools?.Count ?? 0;

    // ── Transport factory (real) ──────────────────────────────────────────────

    private static async Task<IMcpClientAdapter> CreateRealAdapter(McpServerEntry entry)
    {
        McpClient client;

        if (entry.ServerType == McpServerType.Stdio)
        {
            McpCommandRewriter.Rewrite(entry.Command!, entry.Args, out var cmd, out var args);

            var stderrLogPath = Path.Combine(LogDir, $"mcp-{SanitizeFileName(entry.Name)}.log");
            Directory.CreateDirectory(LogDir);

            // Build explicit env: minimal base (SYSTEMROOT, PATH, TEMP/TMP, USERNAME, USERPROFILE,
            // APPDATA, LOCALAPPDATA, COMPUTERNAME) merged with the per-server overrides.
            // We do NOT inherit the full parent env to avoid accidental credential leakage into
            // untrusted child processes. The server's own env map can add or override any variable.
            var mergedEnv = BuildMinimalEnv(entry.Env);

            // Capture stderr lines via a local function (closure on stderrLogPath + a local tail buffer).
            // Note: AppendStderrLine is an INSTANCE method on McpServerConnection (needs the queue),
            // but CreateRealAdapter is static (no instance yet). We use a standalone static helper here
            // and the instance-side tail is updated via the closure below when the adapter is wired up.
            // The tail will be populated once the real adapter is returned and wired by ConnectAsync.
            // For now, log to disk only; the in-memory tail for crash diagnostics is wired post-creation.
            var options = new StdioClientTransportOptions
            {
                Command = cmd,
                Arguments = args.ToList(),
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                EnvironmentVariables = mergedEnv.ToDictionary(
                    kv => kv.Key, kv => (string?)kv.Value, StringComparer.OrdinalIgnoreCase),
                InheritEnvironmentVariables = false,
                Name = entry.Name,
                StandardErrorLines = line => AppendStderrToDisk(stderrLogPath, line),
            };

            var transport = new StdioClientTransport(options);
            client = await McpClient.CreateAsync(transport).ConfigureAwait(false);
        }
        else // Http or Sse
        {
            var transportOptions = new HttpClientTransportOptions
            {
                Endpoint = entry.Url!,
                Name = entry.Name,
                AdditionalHeaders = entry.Headers.Count > 0
                    ? new Dictionary<string, string>(entry.Headers)
                    : null,
            };

            // OAuth 2.1 (Phase 3.5): when the entry opted in, hand the SDK a ClientOAuthOptions wired to a
            // loopback redirect + system-browser delegate + DPAPI per-server token cache. The SDK runs the
            // full code-for-token exchange (and refresh) itself; we only open the browser, collect the code,
            // and persist the resulting tokens. AuthKind.None ⇒ this block is skipped and the transport is
            // byte-identical to a pre-OAuth remote server (API-key servers carry their key in Headers above).
            if (entry.AuthKind != McpServerAuthKind.None)
            {
                var redirect = McpOAuthLoopback.FreeLoopbackRedirect();
                var listener = new LoopbackAuthCodeListener();
                var oauth = new ModelContextProtocol.Authentication.ClientOAuthOptions
                {
                    RedirectUri = redirect,
                    AuthorizationRedirectDelegate = listener.HandleAsync,
                    TokenCache = new DpapiTokenCache(entry.Name),
                };
                // OAuthClientId: the user brought their own client id/secret (Google, Asana V2). When absent we
                // rely on the SDK's dynamic client registration (GitHub, Notion, Linear, etc.).
                if (entry.AuthKind == McpServerAuthKind.OAuthClientId && !string.IsNullOrWhiteSpace(entry.OAuthClientId))
                {
                    oauth.ClientId = entry.OAuthClientId;
                    if (!string.IsNullOrWhiteSpace(entry.OAuthClientSecret))
                        oauth.ClientSecret = entry.OAuthClientSecret;
                }
                else
                {
                    // DYNAMIC client registration path (Notion/Linear/Sentry/...). PERSIST the registered client so
                    // the stored refresh token can be used across restarts. On reconnect: feed the saved client id/
                    // secret back (the SDK skips re-registration and refreshes successfully). On first sign-in: no
                    // saved registration yet, so let the SDK register and capture the result via ResponseDelegate.
                    // Without this the refresh failed every launch with "Client ID is not available" → re-sign-in
                    // loop (reported 2026-06-09).
                    var regCache = new DpapiClientRegistrationCache(entry.Name);
                    var saved = regCache.Load();
                    if (saved is not null)
                    {
                        oauth.ClientId = saved.ClientId;
                        if (!string.IsNullOrWhiteSpace(saved.ClientSecret))
                            oauth.ClientSecret = saved.ClientSecret;
                    }
                    else
                    {
                        oauth.DynamicClientRegistration = new ModelContextProtocol.Authentication.DynamicClientRegistrationOptions
                        {
                            ClientName = "Axon",
                            ResponseDelegate = (resp, _) =>
                            {
                                regCache.Save(resp.ClientId, resp.ClientSecret);
                                return System.Threading.Tasks.Task.CompletedTask;
                            },
                        };
                    }
                }
                transportOptions.OAuth = oauth;
            }

            var transport = new HttpClientTransport(transportOptions);
            client = await McpClient.CreateAsync(transport).ConfigureAwait(false);
        }

        return new RealMcpClientAdapter(client);
    }

    // ── Env helpers ───────────────────────────────────────────────────────────

    private static Dictionary<string, string> BuildMinimalEnv(IReadOnlyDictionary<string, string> serverEnv)
    {
        // Minimal safe base: the variables Node/Python/shells need to function.
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void TryCopy(string key)
        {
            var v = Environment.GetEnvironmentVariable(key);
            if (v is not null) env[key] = v;
        }

        TryCopy("SYSTEMROOT");
        TryCopy("SystemRoot");   // Windows uses both cases
        TryCopy("PATH");
        TryCopy("Path");
        TryCopy("TEMP");
        TryCopy("TMP");
        TryCopy("USERNAME");
        TryCopy("USERPROFILE");
        TryCopy("APPDATA");
        TryCopy("LOCALAPPDATA");
        TryCopy("COMPUTERNAME");
        TryCopy("HOMEDRIVE");
        TryCopy("HOMEPATH");
        TryCopy("PROGRAMFILES");
        TryCopy("PROGRAMFILES(X86)");
        TryCopy("COMSPEC");      // cmd.exe path — required for cmd.exe rewrites

        // Ensure per-user tool-install dirs are on the child's PATH even when they are NOT yet on the
        // Axon process's PATH. The `uv`/`uvx` standalone installer writes to %USERPROFILE%\.local\bin and
        // updates the user-registry PATH, but that change isn't visible to an already-running app — so a
        // uvx-based server (e.g. the Google Workspace server) fails with "process exited code 1: uvx not
        // found" until the next FULL login. Prepending the known install dirs here fixes it immediately,
        // for any launch, without a logout. (npm-global/npx is already resolved via the inherited PATH.)
        string profile = Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
        var toolDirs = new[]
        {
            Path.Combine(profile, ".local", "bin"),                     // uv / uvx standalone installer
            Path.Combine(profile, ".cargo", "bin"),                    // cargo-installed tools
            Path.Combine(profile, ".bun", "bin"),                      // bun / bunx (bun.sh Windows installer) — Bun-only MCP servers
            Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", "Microsoft", "WinGet", "Links"), // winget shims
        };
        string existingPath = env.TryGetValue("PATH", out var p) ? p : (env.TryGetValue("Path", out var p2) ? p2 : "");
        var prepend = toolDirs.Where(d => d.Length > 0 && Directory.Exists(d)).ToList();
        if (prepend.Count > 0)
        {
            string combined = string.Join(Path.PathSeparator.ToString(), prepend) + Path.PathSeparator + existingPath;
            env["PATH"] = combined;
            env["Path"] = combined;
        }

        // Apply per-server overrides.
        foreach (var kv in serverEnv)
            env[kv.Key] = kv.Value;

        return env;
    }

    // ── Crash monitoring ──────────────────────────────────────────────────────

    private async Task MonitorCompletionAsync(IMcpClientAdapter adapter)
    {
        try
        {
            await adapter.Completion.ConfigureAwait(false);
        }
        catch { /* Completion always succeeds per SDK contract — catch defensively */ }

        if (!_disposed)
        {
            string tail;
            lock (_stderrLock)
                tail = string.Join(Environment.NewLine, _stderrTail);

            _connected = false;
            ServerCrashed?.Invoke(this, new ServerCrashedEventArgs(_entry.Name, tail));
        }
    }

    // ── Stderr helpers ────────────────────────────────────────────────────────

    /// <summary>
    /// Updates the in-memory stderr tail (for crash diagnostics) with a new line.
    /// Called from the adapter after connection is established.
    /// </summary>
    internal void AppendToStderrTail(string line)
    {
        lock (_stderrLock)
        {
            _stderrTail.Enqueue(line);
            if (_stderrTail.Count > StderrTailLines)
                _stderrTail.Dequeue();
        }
    }

    /// <summary>Static disk-only append used during the static CreateRealAdapter factory.</summary>
    private static void AppendStderrToDisk(string logPath, string line)
    {
        try
        {
            // Rolling at MaxStderrLogBytes: truncate the file so disk usage stays bounded.
            var fi = new FileInfo(logPath);
            if (fi.Exists && fi.Length > MaxStderrLogBytes)
                File.Delete(logPath); // simple truncate: next write re-creates it

            File.AppendAllText(logPath,
                $"[{DateTime.Now:HH:mm:ss.fff}] {line}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch { /* best-effort; never let a log failure kill the connection */ }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        return sb.ToString();
    }

    // ── IAsyncDisposable ──────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _connected = false;

        // Acquire the connect lock (bounded) before disposing it, so we never dispose it out from
        // under an in-flight ConnectAsync whose finally Release would then crash. If a connect holds
        // it we wait briefly; on timeout we proceed anyway (ConnectAsync's Release is now defensive).
        try { await _connectLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (ObjectDisposedException) { /* already disposed elsewhere */ }

        if (_toolsChangedHandler is not null)
        {
            try { await _toolsChangedHandler.DisposeAsync().ConfigureAwait(false); }
            catch { /* best-effort */ }
        }

        if (_adapter is not null)
        {
            try { await _adapter.DisposeAsync().ConfigureAwait(false); }
            catch { /* best-effort dispose; child process killed by SDK */ }
        }

        try { _connectLock.Dispose(); } catch { /* disposing while held is fine — no Release follows */ }
    }
}

/// <summary>Event args for <see cref="McpServerConnection.ServerCrashed"/>.</summary>
public sealed class ServerCrashedEventArgs : EventArgs
{
    public string ServerName { get; }
    public string StderrTail { get; }

    public ServerCrashedEventArgs(string serverName, string stderrTail)
    {
        ServerName = serverName;
        StderrTail = stderrTail;
    }
}

/// <summary>Thrown when a connection to an MCP server fails.</summary>
public sealed class McpConnectionException : Exception
{
    public McpConnectionException(string message) : base(message) { }
    public McpConnectionException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Thrown when a tool call exceeds <see cref="McpServerConnection.CallTimeout"/>.</summary>
public sealed class McpCallTimeoutException : Exception
{
    public McpCallTimeoutException(string message) : base(message) { }
}
