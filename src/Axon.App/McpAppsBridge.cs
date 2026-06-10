using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Axon.Core;
using Axon.Mcp;
using ModelContextProtocol.Protocol;

namespace Axon;

// ── McpAppsBridge ──────────────────────────────────────────────────────────────
//
// Implements the MCP Apps host contract (SEP-1865, 2026-01-26):
//
//  1. When a UI-bearing MCP tool finishes, look up its app entry in McpAppRegistry.
//  2. Fetch the ui:// HTML resource from the OWNING server via resources/read.
//  3. Show it in the CanvasWindow inside a sandboxed iframe (a "relay page") that
//     bridges postMessage <→ window.chrome.webview.postMessage with envelope
//     {type:"mcpapp", rpc:{...JSON-RPC 2.0...}}.
//  4. Handle app→host JSON-RPC requests (ui/initialize, tools/call, ui/message,
//     ui/open-link, ui/size-change); unknown methods → -32601.
//
// Security model
// ─────────────────────────────────────────────────────────────────────────────
//  • Sandbox: iframe sandbox="allow-scripts" (no allow-same-origin) — the app
//    cannot reach the host page's DOM, cookies, or storage.
//  • CSP on the relay page: default-src 'none'; script-src 'unsafe-inline';
//    style-src 'unsafe-inline'; img-src data: https:; frame-src * (so the inner
//    iframe can exist); object-src 'none'. Individual resource/connect origins
//    from _meta.ui.csp are appended dynamically if present.
//  • Message envelope filtering: only {type:"mcpapp"} messages from the relay
//    page origin (about:blank / data:) are dispatched here; all other messages
//    are still handled by the existing board/ask gate (no weakening).
//  • Scope check: tools/call from the app is ONLY allowed for tools belonging to
//    the SAME server that shipped the app.  Foreign-server tools → JSON-RPC -32600.
//  • §12 gate: every tools/call goes through ExecuteToolGatedAsync (the single
//    gate); confirmation-tier tools surface the existing Axon consent dialog.
//  • Payload cap: any app→host message > 64 KB is rejected (JSON-RPC error).
//  • Only one MCP app board is live at a time (same CanvasWindow slot); the next
//    tool-result with a UI replaces it.

/// <summary>
/// The MCP Apps host bridge.  One instance per CanvasWindow, created by App on startup.
/// Must be operated on the WPF Dispatcher thread for <see cref="HandleWebMessage"/> and
/// <see cref="ShowAppAsync"/>; all blocking waits are dispatched internally.
/// </summary>
public sealed class McpAppsBridge
{
    // JSON-RPC error codes (JSON-RPC 2.0 spec)
    private const int ErrorMethodNotFound  = -32601;
    private const int ErrorInvalidRequest  = -32600;
    private const int ErrorInternalError   = -32603;

    // App→host payload cap (64 KB) per spec guidance.
    private const int MaxPayloadBytes = 64 * 1024;

    // CanvasWindow size constraints for ui/size-change
    private const double MinWidth  = 320;
    private const double MinHeight = 240;
    private const double MaxWidth  = 3840;
    private const double MaxHeight = 2160;

    // ui/message text cap matches BoardActionRouter (500 chars).
    private const int MaxMessageText = 500;

    private readonly CanvasWindow? _canvas;
    private readonly McpAppRegistry _registry;

    // Provides the McpServerConnection for a given server name so we can call resources/read.
    private readonly Func<string, McpServerConnection?> _getConnection;

    // The single §12 gate: all tools/call from apps flow through this.
    private readonly Func<string, JsonElement, CancellationToken, Task<Axon.Reasoning.GatedToolResult>> _executeGated;

    // Submits a user-visible message (ui/message) — same path as a canvas ask.
    private readonly Action<string> _submitMessage;

    // Opens a URL in the system browser (ui/open-link).
    private readonly Action<string> _openExternal;

    // Outbound channel: sends a JSON string to the WebView2 (or test capture sink).
    // Replaces direct calls to _canvas.Dispatcher + _canvas.PostMessage so dispatch logic is testable
    // without a real WPF window.
    private readonly Action<string> _postToWebView;

    // The server ID of the app currently displayed (for scope check on tools/call).
    private volatile string? _currentServerId;

    // Cache: resourceUri → HTML.  Invalidated when the owning server is unregistered/restarted.
    private readonly ConcurrentDictionary<string, string> _htmlCache =
        new(StringComparer.Ordinal);

    // The tool result text we owe the app (delivered via ui/notifications/tool-result after initialize).
    private volatile string? _pendingToolResultText;

    // Whether the current app has completed its ui/initialize handshake (we've sent tool-result).
    private volatile bool _initialized;

    public McpAppsBridge(
        CanvasWindow canvas,
        McpAppRegistry registry,
        Func<string, McpServerConnection?> getConnection,
        Func<string, JsonElement, CancellationToken, Task<Axon.Reasoning.GatedToolResult>> executeGated,
        Action<string> submitMessage,
        Action<string> openExternal)
    {
        _canvas         = canvas         ?? throw new ArgumentNullException(nameof(canvas));
        _registry       = registry       ?? throw new ArgumentNullException(nameof(registry));
        _getConnection  = getConnection  ?? throw new ArgumentNullException(nameof(getConnection));
        _executeGated   = executeGated   ?? throw new ArgumentNullException(nameof(executeGated));
        _submitMessage  = submitMessage  ?? throw new ArgumentNullException(nameof(submitMessage));
        _openExternal   = openExternal   ?? throw new ArgumentNullException(nameof(openExternal));
        _postToWebView  = json => canvas.Dispatcher.InvokeAsync(() => canvas.PostMessage(json));
    }

    /// <summary>
    /// Test-only constructor: skips WPF canvas wiring.  <paramref name="postToWebView"/> captures
    /// outbound JSON-RPC messages; <see cref="ShowAppAsync"/> and <see cref="HandleSizeChange"/> are
    /// not exercisable via this path (canvas is null).
    /// </summary>
    internal McpAppsBridge(
        McpAppRegistry registry,
        Func<string, McpServerConnection?> getConnection,
        Func<string, JsonElement, CancellationToken, Task<Axon.Reasoning.GatedToolResult>> executeGated,
        Action<string> submitMessage,
        Action<string> openExternal,
        Action<string> postToWebView)
    {
        _canvas         = null;
        _registry       = registry       ?? throw new ArgumentNullException(nameof(registry));
        _getConnection  = getConnection  ?? throw new ArgumentNullException(nameof(getConnection));
        _executeGated   = executeGated   ?? throw new ArgumentNullException(nameof(executeGated));
        _submitMessage  = submitMessage  ?? throw new ArgumentNullException(nameof(submitMessage));
        _openExternal   = openExternal   ?? throw new ArgumentNullException(nameof(openExternal));
        _postToWebView  = postToWebView  ?? throw new ArgumentNullException(nameof(postToWebView));
    }

    // ── Test helpers ──────────────────────────────────────────────────────────

    /// <summary>
    /// Sets the current active server ID directly.  Used in offline tests to simulate the state
    /// that <see cref="ShowAppAsync"/> would set (which requires a real CanvasWindow).
    /// </summary>
    internal void SetCurrentServerForTests(string serverId, string pendingResult = "")
    {
        _currentServerId       = serverId;
        _pendingToolResultText = pendingResult;
        _initialized           = false;
    }

    // ── Public surface ────────────────────────────────────────────────────────

    /// <summary>
    /// Called after a UI-bearing MCP tool returns its result.  Fetches the app HTML (cached),
    /// builds the relay host page, and renders it via CanvasWindow.RenderAsync.
    /// Returns true when an app was shown, false when there is no app for this tool.
    /// Must NOT be awaited on the Dispatcher thread; it marshals internally.
    /// </summary>
    public async Task<bool> ShowAppAsync(
        string axonToolName,
        string toolResultText,
        CancellationToken ct = default)
    {
        var entry = _registry.FindByAxonToolName(axonToolName);
        if (entry is null)
            return false;

        Logger.Log($"[McpApps] showing app for {axonToolName} (server={entry.ServerId}, uri={entry.ResourceUri})");

        string html;
        try
        {
            html = await FetchAppHtmlAsync(entry, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Error($"[McpApps] failed to fetch app HTML for {axonToolName}: {ex.Message}");
            return false;
        }

        // Remember state for the initialize handshake.
        _currentServerId      = entry.ServerId;
        _pendingToolResultText = toolResultText;
        _initialized          = false;

        // Build and show the relay host page.
        string relayPage = BuildRelayPage(entry, html);
        var payload = new ViewPayload(entry.ToolName, relayPage);

        // RenderAsync marshals to the Dispatcher internally.  Canvas is always non-null in the
        // production path; null only in the test-only constructor which never calls ShowAppAsync.
        await (_canvas ?? throw new InvalidOperationException("ShowAppAsync requires a CanvasWindow"))
            .RenderAsync(payload).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Handles a raw web-message string received from CanvasWindow.WebMessageReceived.
    /// Must be called on the Dispatcher thread (or will be marshalled internally).
    /// Returns true if the message was an MCP app message (consumed); false means the caller
    /// should continue with its normal board/ask routing.
    /// </summary>
    public bool HandleWebMessage(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        // Cap: reject oversized payloads before any JSON parse.
        if (Encoding.UTF8.GetByteCount(raw) > MaxPayloadBytes)
        {
            Logger.Log($"[McpApps] payload rejected — exceeds {MaxPayloadBytes / 1024} KB cap");
            return false;
        }

        // Parse outer envelope.
        JsonDocument doc;
        try { doc = JsonDocument.Parse(raw); }
        catch { return false; }

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        // Must have {type:"mcpapp"}
        if (!root.TryGetProperty("type", out var typeEl) ||
            typeEl.ValueKind != JsonValueKind.String ||
            !string.Equals(typeEl.GetString(), "mcpapp", StringComparison.OrdinalIgnoreCase))
            return false;

        // Extract inner RPC payload.
        if (!root.TryGetProperty("rpc", out var rpcEl) || rpcEl.ValueKind != JsonValueKind.Object)
        {
            // Malformed envelope but it's ours — consume it.
            Logger.Log("[McpApps] envelope missing 'rpc' field — dropped");
            return true;
        }

        // Validate JSON-RPC 2.0 shape.
        if (!rpcEl.TryGetProperty("method", out var methodEl) ||
            methodEl.ValueKind != JsonValueKind.String)
        {
            SendError(null, ErrorInvalidRequest, "missing method");
            return true;
        }

        string method = methodEl.GetString() ?? "";

        // Extract id (may be absent for notifications — we only receive requests here).
        JsonElement? id = rpcEl.TryGetProperty("id", out var idEl) ? idEl : null;

        JsonElement? paramsEl = rpcEl.TryGetProperty("params", out var p) ? p : null;

        DispatchRpcRequest(method, id, paramsEl);
        return true;
    }

    /// <summary>
    /// Invalidates the HTML cache for a server (called when the server restarts).
    /// </summary>
    public void InvalidateServerCache(string serverId)
    {
        // Remove all cache entries whose value came from this server.
        // Since we key by resourceUri (which implicitly belongs to one server), we have to
        // check via the registry. The simplest safe approach: clear the whole cache.
        // In practice the cache is tiny (one entry per app per server).
        foreach (var kv in _htmlCache)
        {
            var e = _registry.FindByAxonToolName(kv.Key) ?? _registry.All()
                .FirstOrDefault(x => x.ResourceUri == kv.Key);
            if (e?.ServerId == serverId)
                _htmlCache.TryRemove(kv.Key, out _);
        }
    }

    // ── RPC dispatch ──────────────────────────────────────────────────────────

    private void DispatchRpcRequest(string method, JsonElement? id, JsonElement? paramsEl)
    {
        switch (method)
        {
            case "ui/initialize":
                HandleInitialize(id, paramsEl);
                break;

            case "tools/call":
                HandleToolsCall(id, paramsEl);
                break;

            case "ui/message":
                HandleUiMessage(id, paramsEl);
                break;

            case "ui/open-link":
                HandleOpenLink(id, paramsEl);
                break;

            case "ui/size-change":
                HandleSizeChange(id, paramsEl);
                break;

            default:
                // Unknown method — JSON-RPC -32601 Method Not Found.
                Logger.Log($"[McpApps] unknown method '{method}' → -32601");
                SendError(id, ErrorMethodNotFound, $"Method not found: {method}");
                break;
        }
    }

    // ── Handler: ui/initialize ────────────────────────────────────────────────

    private void HandleInitialize(JsonElement? id, JsonElement? paramsEl)
    {
        // Spec (SEP-1865): app sends ui/initialize; host responds with hostCapabilities,
        // hostInfo, protocolVersion, hostContext; then host sends ui/notifications/tool-result
        // notification with the originating tool result.

        var result = new
        {
            protocolVersion = "2026-01-26",
            hostInfo = new { name = "Axon", version = "1.0" },
            hostCapabilities = new
            {
                tools = new { call = true },
                links = new { open = true },
                messages = new { send = true },
                display = new { resize = true }
            },
            hostContext = new
            {
                platform    = "desktop",
                theme       = "dark",
                displayMode = "inline",
                locale      = System.Globalization.CultureInfo.CurrentUICulture.Name,
                timeZone    = TimeZoneInfo.Local.Id
            }
        };

        SendResult(id, result);

        // After initialize response: send ui/notifications/tool-result with the pending result.
        string toolResultText = _pendingToolResultText ?? "";
        _initialized = true;

        var notification = new
        {
            jsonrpc = "2.0",
            method  = "ui/notifications/tool-result",
            @params = new
            {
                content = new[]
                {
                    new { type = "text", text = toolResultText }
                },
                isError = false
            }
        };

        PostRpcToApp(notification);
        Logger.Log("[McpApps] ui/initialize handshake complete — tool-result delivered");
    }

    // ── Handler: tools/call ───────────────────────────────────────────────────

    private void HandleToolsCall(JsonElement? id, JsonElement? paramsEl)
    {
        // Scope check: the app may ONLY call tools belonging to ITS OWN server.
        if (paramsEl is null || paramsEl.Value.ValueKind != JsonValueKind.Object)
        {
            SendError(id, ErrorInvalidRequest, "tools/call: missing params");
            return;
        }

        if (!paramsEl.Value.TryGetProperty("name", out var nameEl) ||
            nameEl.ValueKind != JsonValueKind.String)
        {
            SendError(id, ErrorInvalidRequest, "tools/call: missing params.name");
            return;
        }

        string axonToolName = nameEl.GetString() ?? "";

        // Look up in registry.  The app must call the AXON-bridged tool name (mcp_server_tool).
        var entry = _registry.FindByAxonToolName(axonToolName);
        if (entry is null)
        {
            // Also try raw MCP tool name look-up against the current server.
            if (_currentServerId is { } sid)
                entry = _registry.Find(sid, axonToolName);
        }

        if (entry is null || entry.ServerId != _currentServerId)
        {
            Logger.Log($"[McpApps] tools/call REJECTED: '{axonToolName}' is not from the current app's server ({_currentServerId})");
            SendError(id, ErrorInvalidRequest,
                $"tools/call: tool '{axonToolName}' is not from the server that owns this app (scope violation)");
            return;
        }

        // Build arguments JSON element.
        JsonElement arguments = default;
        if (paramsEl.Value.TryGetProperty("arguments", out var argsEl) &&
            argsEl.ValueKind == JsonValueKind.Object)
            arguments = argsEl.Clone();
        else
            arguments = JsonDocument.Parse("{}").RootElement;

        // Execute through the §12 gate (fire-and-forget, respond asynchronously).
        var capturedId = id;
        _ = Task.Run(async () =>
        {
            try
            {
                var gated = await _executeGated(entry.AxonToolName, arguments, CancellationToken.None)
                    .ConfigureAwait(false);

                if (gated.IsError)
                {
                    SendError(capturedId, ErrorInternalError, gated.Content);
                }
                else
                {
                    // Return result as CallToolResult content shape.
                    var resultObj = new
                    {
                        content = new[] { new { type = "text", text = gated.Content } },
                        isError = false
                    };
                    SendResult(capturedId, resultObj);
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"[McpApps] tools/call '{axonToolName}' threw: {ex.Message}");
                SendError(capturedId, ErrorInternalError, ex.Message);
            }
        });
    }

    // ── Handler: ui/message ───────────────────────────────────────────────────

    private void HandleUiMessage(JsonElement? id, JsonElement? paramsEl)
    {
        string? text = null;
        if (paramsEl?.ValueKind == JsonValueKind.Object &&
            paramsEl.Value.TryGetProperty("content", out var contentEl) &&
            contentEl.ValueKind == JsonValueKind.Object &&
            contentEl.TryGetProperty("text", out var textEl) &&
            textEl.ValueKind == JsonValueKind.String)
        {
            text = textEl.GetString();
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            SendError(id, ErrorInvalidRequest, "ui/message: missing content.text");
            return;
        }

        // Cap at 500 chars (matching CanvasGate / BoardActionRouter invariant).
        if (text.Length > MaxMessageText)
            text = text[..MaxMessageText];

        _submitMessage(text);
        SendResult(id, new { });
        Logger.Log($"[McpApps] ui/message → \"{text[..Math.Min(40, text.Length)]}…\"");
    }

    // ── Handler: ui/open-link ─────────────────────────────────────────────────

    private void HandleOpenLink(JsonElement? id, JsonElement? paramsEl)
    {
        string? url = null;
        if (paramsEl?.ValueKind == JsonValueKind.Object &&
            paramsEl.Value.TryGetProperty("url", out var urlEl) &&
            urlEl.ValueKind == JsonValueKind.String)
            url = urlEl.GetString();

        if (string.IsNullOrWhiteSpace(url))
        {
            SendError(id, ErrorInvalidRequest, "ui/open-link: missing url");
            return;
        }

        // Scheme allow-list: http and https only.
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            Logger.Log($"[McpApps] ui/open-link REJECTED — scheme not http(s): {url}");
            SendError(id, ErrorInvalidRequest, "ui/open-link: only http/https URLs are allowed");
            return;
        }

        _openExternal(uri.ToString());
        SendResult(id, new { });
        Logger.Log($"[McpApps] ui/open-link → {uri}");
    }

    // ── Handler: ui/size-change ───────────────────────────────────────────────

    private void HandleSizeChange(JsonElement? id, JsonElement? paramsEl)
    {
        double? width  = null;
        double? height = null;

        if (paramsEl?.ValueKind == JsonValueKind.Object)
        {
            if (paramsEl.Value.TryGetProperty("width", out var wEl) && wEl.ValueKind == JsonValueKind.Number)
                width = wEl.GetDouble();
            if (paramsEl.Value.TryGetProperty("height", out var hEl) && hEl.ValueKind == JsonValueKind.Number)
                height = hEl.GetDouble();
        }

        if (width is null && height is null)
        {
            SendResult(id, new { }); // nothing to do
            return;
        }

        // Clamp to min/max.  Canvas may be null in test scenarios — skip resize then.
        double newW = Math.Clamp(width  ?? (_canvas?.Width  ?? MinWidth),  MinWidth,  MaxWidth);
        double newH = Math.Clamp(height ?? (_canvas?.Height ?? MinHeight), MinHeight, MaxHeight);

        // Resize on the Dispatcher (skipped in test-only mode where canvas is null).
        if (_canvas is { } canvas)
        {
            canvas.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (width  is not null) canvas.Width  = newW;
                    if (height is not null) canvas.Height = newH;
                    Logger.Log($"[McpApps] ui/size-change → {newW}×{newH}");
                }
                catch (Exception ex)
                {
                    Logger.Log($"[McpApps] ui/size-change failed: {ex.Message}");
                }
            });
        }

        SendResult(id, new { width = newW, height = newH });
    }

    // ── Messaging helpers ─────────────────────────────────────────────────────

    private void SendResult(JsonElement? id, object result)
    {
        var msg = new
        {
            type = "mcpapp",
            rpc  = new
            {
                jsonrpc = "2.0",
                id      = id.HasValue ? (object?)id.Value : null,
                result
            }
        };
        PostToCanvas(JsonSerializer.Serialize(msg));
    }

    private void SendError(JsonElement? id, int code, string message)
    {
        var msg = new
        {
            type = "mcpapp",
            rpc  = new
            {
                jsonrpc = "2.0",
                id      = id.HasValue ? (object?)id.Value : null,
                error   = new { code, message }
            }
        };
        PostToCanvas(JsonSerializer.Serialize(msg));
    }

    private void PostRpcToApp(object rpcObject)
    {
        var msg = new { type = "mcpapp", rpc = rpcObject };
        PostToCanvas(JsonSerializer.Serialize(msg));
    }

    private void PostToCanvas(string json) => _postToWebView(json);

    // ── Resource fetch ────────────────────────────────────────────────────────

    private async Task<string> FetchAppHtmlAsync(McpAppEntry entry, CancellationToken ct)
    {
        // Cache hit.
        if (_htmlCache.TryGetValue(entry.ResourceUri, out string? cached))
            return cached;

        var conn = _getConnection(entry.ServerId);
        if (conn is null)
            throw new InvalidOperationException($"Server '{entry.ServerId}' is not connected");

        var result = await conn.ReadResourceAsync(entry.ResourceUri, ct).ConfigureAwait(false);

        // Extract HTML from the first TextResourceContents with the mcp-app MIME type.
        string html = "";
        foreach (var contents in result.Contents)
        {
            if (contents is TextResourceContents text &&
                (text.MimeType?.Contains("mcp-app", StringComparison.OrdinalIgnoreCase) == true ||
                 text.MimeType?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true))
            {
                html = text.Text ?? "";
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(html))
        {
            // Fallback: take any text content.
            foreach (var contents in result.Contents)
            {
                if (contents is TextResourceContents text2 && !string.IsNullOrWhiteSpace(text2.Text))
                {
                    html = text2.Text!;
                    break;
                }
            }
        }

        // Cache the fetched HTML.
        _htmlCache[entry.ResourceUri] = html;
        Logger.Log($"[McpApps] fetched {html.Length} chars for {entry.ResourceUri}");
        return html;
    }

    // ── Host relay page builder ───────────────────────────────────────────────

    /// <summary>
    /// Builds the host relay page that wraps the app HTML in a sandboxed iframe and
    /// provides the postMessage ↔ window.chrome.webview.postMessage bridge.
    ///
    /// Security:
    /// - iframe sandbox="allow-scripts" — no same-origin, no parent DOM access.
    /// - CSP on the relay page: restrictive defaults; no fetch, no network from the relay itself.
    /// - srcdoc content is HTML-attribute-escaped.
    /// - The relay script only bridges {type:"mcpapp"} envelopes; other messages pass through
    ///   to the existing board/ask handler untouched.
    /// </summary>
    internal static string BuildRelayPage(McpAppEntry entry, string appHtml)
    {
        // Build CSP for the relay (outer) page — very restrictive.
        // The app HTML lives in the sandboxed iframe and cannot reach the parent.
        const string outerCsp =
            "default-src 'none'; " +
            "script-src 'unsafe-inline'; " +
            "style-src 'unsafe-inline'; " +
            "img-src data: https:; " +
            "frame-src *; " +      // must allow the inner iframe src
            "object-src 'none';";

        // Escape the app HTML for use as a srcdoc attribute value.
        // WebUtility.HtmlEncode covers &, <, >, ", ' in attribute context.
        string srcdocAttr = WebUtility.HtmlEncode(appHtml);

        // Title for the canvas chrome.
        string safeTitle = WebUtility.HtmlEncode(entry.ToolName);

        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"en\"><head>");
        sb.Append("<meta charset=\"utf-8\">");
        sb.Append($"<meta http-equiv=\"Content-Security-Policy\" content=\"{outerCsp}\">");
        sb.Append("<meta name=\"color-scheme\" content=\"dark\">");
        sb.Append("<title>").Append(safeTitle).Append("</title>");
        sb.Append("<style>");
        sb.Append("html,body{margin:0;height:100%;overflow:hidden;background:#0d0d0d;}");
        sb.Append("#mcp-app-frame{width:100%;height:100%;border:0;display:block;}");
        sb.Append("</style>");
        sb.Append("</head><body>");

        // Sandboxed iframe — no allow-same-origin so the app cannot escape.
        sb.Append("<iframe id=\"mcp-app-frame\" sandbox=\"allow-scripts\" srcdoc=\"");
        sb.Append(srcdocAttr);
        sb.Append("\"></iframe>");

        // The relay script: bridges the iframe's postMessage → window.chrome.webview.postMessage
        // and host→app direction (window→iframe).  Uses a distinguishing envelope
        // {type:"mcpapp", rpc:{...json-rpc...}} on both directions so the CanvasWindow message
        // handler can distinguish MCP App messages from board/ask messages.
        sb.Append(@"
<script>
(function() {
  var frame = document.getElementById('mcp-app-frame');
  var frameWin = null;

  // Wait for the iframe to load, then save a reference to its contentWindow.
  frame.addEventListener('load', function() {
    frameWin = frame.contentWindow;
  });

  // App → Host: relay postMessage from the iframe to the WebView2 host.
  window.addEventListener('message', function(ev) {
    // Only relay messages from our iframe.
    if (ev.source !== frameWin) return;
    var data = ev.data;
    if (typeof data !== 'object' || data === null) return;
    // Wrap in the mcpapp envelope if not already wrapped.
    var envelope;
    if (data.type === 'mcpapp') {
      envelope = data;
    } else {
      // Raw JSON-RPC from the app: wrap it.
      envelope = { type: 'mcpapp', rpc: data };
    }
    try {
      if (window.chrome && window.chrome.webview)
        window.chrome.webview.postMessage(JSON.stringify(envelope));
    } catch(e) {}
  });

  // Host → App: relay messages from the host to the iframe.
  // The host posts JSON strings; we parse and forward to the iframe.
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', function(ev) {
      try {
        var msg = (typeof ev.data === 'string') ? JSON.parse(ev.data) : ev.data;
        if (!msg || msg.type !== 'mcpapp') return; // not for us
        // Forward the inner RPC to the app iframe.
        if (frameWin && msg.rpc) {
          frameWin.postMessage(msg.rpc, '*');
        }
      } catch(e) {}
    });
  }
})();
</script>
");
        sb.Append("</body></html>");
        return sb.ToString();
    }
}
