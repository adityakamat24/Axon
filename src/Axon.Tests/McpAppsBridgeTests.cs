using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Axon.Mcp;
using Axon.Reasoning;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

// ── McpApps host offline coverage (SEP-1865) ────────────────────────────────────
//
//  1. McpAppRegistry — register / find / invalidate
//  2. McpToolBridge.TryRegisterAppUi — _meta.ui.resourceUri capture
//  3. McpAppsBridge.BuildRelayPage — sandbox attr, CSP, srcdoc escaping
//  4. McpAppsBridge.HandleWebMessage — JSON-RPC dispatch (initialize handshake,
//     tools/call scope rejection, unknown method → -32601, oversize payload cap)
//  5. ui/open-link scheme allow-list (http/https pass; ftp/javascript fail)
//
//  All pure-logic, no real WebView2 — uses the internal test constructor that
//  accepts an Action<string> capture sink instead of a WPF CanvasWindow.

namespace Axon.Tests;

// ─────────────────────────────────────────────────────────────────────────────
// 1. McpAppRegistry — register / find / invalidate
// ─────────────────────────────────────────────────────────────────────────────

public sealed class McpAppRegistryTests
{
    [Fact]
    public void Register_And_FindByAxonToolName_Roundtrips()
    {
        var reg = new McpAppRegistry();
        var entry = new McpAppEntry("srv1", "mytool", "mcp_srv1_mytool", "ui://srv1/mytool");
        reg.Register(entry);

        var found = reg.FindByAxonToolName("mcp_srv1_mytool");
        Assert.NotNull(found);
        Assert.Equal("srv1", found!.ServerId);
        Assert.Equal("mytool", found.ToolName);
        Assert.Equal("ui://srv1/mytool", found.ResourceUri);
    }

    [Fact]
    public void Find_ByServerId_And_ToolName_Works()
    {
        var reg = new McpAppRegistry();
        reg.Register(new McpAppEntry("s", "t", "mcp_s_t", "ui://s/t"));
        var found = reg.Find("s", "t");
        Assert.NotNull(found);
        Assert.Equal("mcp_s_t", found!.AxonToolName);
    }

    [Fact]
    public void FindByAxonToolName_ReturnsNull_WhenNotRegistered()
    {
        var reg = new McpAppRegistry();
        Assert.Null(reg.FindByAxonToolName("mcp_unknown_tool"));
    }

    [Fact]
    public void Register_Overwrites_ExistingEntry_Idempotently()
    {
        var reg = new McpAppRegistry();
        reg.Register(new McpAppEntry("s", "t", "mcp_s_t", "ui://s/t/v1"));
        reg.Register(new McpAppEntry("s", "t", "mcp_s_t", "ui://s/t/v2"));
        var found = reg.FindByAxonToolName("mcp_s_t");
        Assert.Equal("ui://s/t/v2", found!.ResourceUri);
    }

    [Fact]
    public void InvalidateServer_RemovesOnlyThatServer()
    {
        var reg = new McpAppRegistry();
        reg.Register(new McpAppEntry("srv_a", "tool1", "mcp_srv_a_tool1", "ui://srv_a/tool1"));
        reg.Register(new McpAppEntry("srv_b", "tool2", "mcp_srv_b_tool2", "ui://srv_b/tool2"));

        reg.InvalidateServer("srv_a");

        Assert.Null(reg.FindByAxonToolName("mcp_srv_a_tool1"));
        Assert.NotNull(reg.FindByAxonToolName("mcp_srv_b_tool2"));
    }

    [Fact]
    public void All_ReturnsAllRegisteredEntries()
    {
        var reg = new McpAppRegistry();
        reg.Register(new McpAppEntry("s", "a", "mcp_s_a", "ui://s/a"));
        reg.Register(new McpAppEntry("s", "b", "mcp_s_b", "ui://s/b"));
        Assert.Equal(2, reg.All().Count);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 2. McpToolBridge.TryRegisterAppUi — _meta.ui.resourceUri capture
// ─────────────────────────────────────────────────────────────────────────────

public sealed class TryRegisterAppUiTests
{
    // Build a McpClientTool from a Tool that has _meta.ui.resourceUri set.
    private static McpClientTool BuildToolWithMeta(string name, JsonObject? meta)
    {
        var protocolTool = new Tool
        {
            Name = name,
            Description = "test tool",
            InputSchema = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone(),
            Meta = meta,
        };

        var ctor = typeof(McpClientTool)
            .GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length)
            .First();
        var args = ctor.GetParameters().Select(p =>
            p.ParameterType == typeof(Tool) ? (object?)protocolTool
            : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
        return (McpClientTool)ctor.Invoke(args);
    }

    [Fact]
    public void WithValidUiMeta_Registers_Entry()
    {
        var reg = new McpAppRegistry();
        var meta = new JsonObject
        {
            ["ui"] = new JsonObject { ["resourceUri"] = "ui://myserver/calculator" }
        };
        var tool = BuildToolWithMeta("calculator", meta);

        McpToolBridge.TryRegisterAppUi(reg, "myserver", tool, "mcp_myserver_calculator");

        var entry = reg.FindByAxonToolName("mcp_myserver_calculator");
        Assert.NotNull(entry);
        Assert.Equal("myserver", entry!.ServerId);
        Assert.Equal("calculator", entry.ToolName);
        Assert.Equal("mcp_myserver_calculator", entry.AxonToolName);
        Assert.Equal("ui://myserver/calculator", entry.ResourceUri);
    }

    [Fact]
    public void WithNullMeta_DoesNotRegister()
    {
        var reg = new McpAppRegistry();
        var tool = BuildToolWithMeta("no_ui", meta: null);
        McpToolBridge.TryRegisterAppUi(reg, "srv", tool, "mcp_srv_no_ui");
        Assert.Null(reg.FindByAxonToolName("mcp_srv_no_ui"));
    }

    [Fact]
    public void WithMissingUiKey_DoesNotRegister()
    {
        var reg = new McpAppRegistry();
        var meta = new JsonObject { ["other"] = "stuff" };
        var tool = BuildToolWithMeta("t", meta);
        McpToolBridge.TryRegisterAppUi(reg, "srv", tool, "mcp_srv_t");
        Assert.Null(reg.FindByAxonToolName("mcp_srv_t"));
    }

    [Fact]
    public void WithMissingResourceUri_DoesNotRegister()
    {
        var reg = new McpAppRegistry();
        var meta = new JsonObject { ["ui"] = new JsonObject { ["other"] = "x" } };
        var tool = BuildToolWithMeta("t", meta);
        McpToolBridge.TryRegisterAppUi(reg, "srv", tool, "mcp_srv_t");
        Assert.Null(reg.FindByAxonToolName("mcp_srv_t"));
    }

    [Fact]
    public void WithNonUiScheme_DoesNotRegister()
    {
        // Only ui:// URIs are supported per spec.
        var reg = new McpAppRegistry();
        var meta = new JsonObject
        {
            ["ui"] = new JsonObject { ["resourceUri"] = "https://example.com/app" }
        };
        var tool = BuildToolWithMeta("t", meta);
        McpToolBridge.TryRegisterAppUi(reg, "srv", tool, "mcp_srv_t");
        Assert.Null(reg.FindByAxonToolName("mcp_srv_t"));
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 3. McpAppsBridge.BuildRelayPage — sandbox attr, CSP, srcdoc escaping
// ─────────────────────────────────────────────────────────────────────────────

public sealed class BuildRelayPageTests
{
    private static string Page(string appHtml = "<p>Hello</p>") =>
        McpAppsBridge.BuildRelayPage(
            new McpAppEntry("s", "mytool", "mcp_s_mytool", "ui://s/mytool"),
            appHtml);

    [Fact]
    public void ContainsSandboxAllowScripts_WithoutAllowSameOrigin()
    {
        var html = Page();
        Assert.Contains("sandbox=\"allow-scripts\"", html);
        Assert.DoesNotContain("allow-same-origin", html);
    }

    [Fact]
    public void ContainsRestrictiveCsp()
    {
        var html = Page();
        // CSP meta tag must be present
        Assert.Contains("Content-Security-Policy", html);
        Assert.Contains("default-src 'none'", html);
        Assert.Contains("script-src 'unsafe-inline'", html);
        Assert.Contains("object-src 'none'", html);
        // frame-src must allow * so the inner iframe can load
        Assert.Contains("frame-src *", html);
    }

    [Fact]
    public void SrcdocEscapesHtmlSpecialChars()
    {
        // srcdoc is an HTML attribute value — <, >, & and " must be escaped so they cannot
        // break out of the attribute and inject markup into the relay page.
        var appHtml = "<script>alert(\"xss\")</script>&<b>bold</b>";
        var html = Page(appHtml);

        // The raw unescaped version must NOT appear inside srcdoc attribute.
        Assert.DoesNotContain("srcdoc=\"" + appHtml, html);

        // HTML-encoded forms must be present.
        Assert.Contains("&lt;", html);  // < → &lt;
        Assert.Contains("&gt;", html);  // > → &gt;
        Assert.Contains("&amp;", html); // & → &amp;
        Assert.Contains("&quot;", html); // " → &quot;
    }

    [Fact]
    public void SrcdocAttribute_IsInsideIframeTag()
    {
        var html = Page("<p>app</p>");
        // The iframe element with id mcp-app-frame must carry the srcdoc attribute.
        Assert.Contains("<iframe id=\"mcp-app-frame\"", html);
        Assert.Contains("srcdoc=", html);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Test helpers — a stub bridge that captures outbound messages via the
// internal constructor (no WPF CanvasWindow required).
// ─────────────────────────────────────────────────────────────────────────────

file static class BridgeFactory
{
    /// <summary>
    /// Builds an McpAppsBridge with a registry that has <paramref name="entry"/> pre-seeded.
    /// <paramref name="sent"/> captures outbound JSON-RPC messages (what the bridge "sends" to the app).
    /// <paramref name="activeServerId"/> primes the current-server state (simulates post-ShowAppAsync state).
    /// </summary>
    public static McpAppsBridge Create(
        McpAppEntry entry,
        List<string> sent,
        Func<string, JsonElement, CancellationToken, Task<GatedToolResult>>? executeGated = null,
        Action<string>? submitMessage = null,
        Action<string>? openExternal = null,
        string? activeServerId = null)
    {
        var reg = new McpAppRegistry();
        reg.Register(entry);

        var bridge = new McpAppsBridge(
            registry: reg,
            getConnection: _ => null,  // not used by dispatch tests
            executeGated: executeGated ?? ((_, _, _) => Task.FromResult(new GatedToolResult("ok", false, true))),
            submitMessage: submitMessage ?? (_ => { }),
            openExternal: openExternal ?? (_ => { }),
            postToWebView: json => sent.Add(json));

        // Prime current-server state (so tools/call scope checks work without a real canvas).
        if (activeServerId is not null)
            bridge.SetCurrentServerForTests(activeServerId);

        return bridge;
    }

    /// <summary>Sends a JSON-RPC request envelope as if it came from the app iframe.</summary>
    public static bool Send(McpAppsBridge bridge, string method, object? @params, int id = 1)
    {
        var rpc = new
        {
            jsonrpc = "2.0",
            id,
            method,
            @params
        };
        var envelope = JsonSerializer.Serialize(new { type = "mcpapp", rpc });
        return bridge.HandleWebMessage(envelope);
    }

    /// <summary>Parse the last captured message and return the RPC sub-object.</summary>
    public static JsonElement LastRpc(List<string> sent)
    {
        var doc = JsonDocument.Parse(sent.Last());
        return doc.RootElement.GetProperty("rpc");
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 4. HandleWebMessage — JSON-RPC dispatch
// ─────────────────────────────────────────────────────────────────────────────

public sealed class McpAppsBridgeDispatchTests
{
    private static readonly McpAppEntry TestEntry =
        new McpAppEntry("myserver", "calculator", "mcp_myserver_calculator", "ui://myserver/calculator");

    [Fact]
    public void NonMcpappEnvelope_ReturnsFalse()
    {
        var sent = new List<string>();
        var bridge = BridgeFactory.Create(TestEntry, sent);
        // A normal board message (no "type":"mcpapp") must NOT be consumed.
        bool consumed = bridge.HandleWebMessage("""{"ask":"what is 2+2"}""");
        Assert.False(consumed);
        Assert.Empty(sent);
    }

    [Fact]
    public void OversizedPayload_IsRejected_AndReturnsFalse()
    {
        var sent = new List<string>();
        var bridge = BridgeFactory.Create(TestEntry, sent);
        // Build a payload that is > 64 KB.
        var bigValue = new string('x', 70_000);
        var raw = JsonSerializer.Serialize(new
        {
            type = "mcpapp",
            rpc  = new { jsonrpc = "2.0", id = 1, method = "ui/message",
                         @params = new { content = new { text = bigValue } } }
        });
        bool consumed = bridge.HandleWebMessage(raw);
        // Oversized: rejected before parsing → returns false (not consumed as valid app traffic)
        Assert.False(consumed);
        Assert.Empty(sent); // no response sent
    }

    [Fact]
    public void UnknownMethod_Returns_Error32601()
    {
        var sent = new List<string>();
        var bridge = BridgeFactory.Create(TestEntry, sent);
        bool consumed = BridgeFactory.Send(bridge, "unknown/method", null);
        Assert.True(consumed);

        var rpc = BridgeFactory.LastRpc(sent);
        var error = rpc.GetProperty("error");
        Assert.Equal(-32601, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public void Initialize_Handshake_SendsResult_ThenToolResultNotification()
    {
        var sent = new List<string>();
        var bridge = BridgeFactory.Create(TestEntry, sent);

        // Prime the pending tool result (normally done by ShowAppAsync — we set it via HandleWebMessage
        // calling ShowAppAsync would need canvas; instead we simulate the state by sending ui/initialize
        // directly and checking the outbound shape).
        bool consumed = BridgeFactory.Send(bridge, "ui/initialize",
            new { protocolVersion = "2026-01-26", clientInfo = new { name = "TestApp", version = "1.0" } });

        Assert.True(consumed);
        // Two messages: the result reply, then the notification.
        Assert.Equal(2, sent.Count);

        // First: JSON-RPC result with hostCapabilities.
        var result = BridgeFactory.LastRpc(sent.Take(1).ToList());
        var resultObj = result.GetProperty("result");
        Assert.Equal("2026-01-26", resultObj.GetProperty("protocolVersion").GetString());
        Assert.True(resultObj.GetProperty("hostCapabilities").GetProperty("tools").GetProperty("call").GetBoolean());

        // Second: ui/notifications/tool-result notification (no id = notification).
        var notif = BridgeFactory.LastRpc(sent.Skip(1).ToList());
        Assert.Equal("ui/notifications/tool-result", notif.GetProperty("method").GetString());
        Assert.False(notif.TryGetProperty("id", out _)); // notifications must not carry an id
    }

    [Fact]
    public void ToolsCall_ForeignServer_IsRejected_WithScopeError()
    {
        var sent = new List<string>();
        // Prime server state so the scope check has a concrete current server to compare against.
        var bridge = BridgeFactory.Create(TestEntry, sent, activeServerId: "myserver");

        // Attempt to call a tool that belongs to a DIFFERENT server.
        bool consumed = BridgeFactory.Send(bridge, "tools/call",
            new { name = "mcp_OTHER_server_evil", arguments = new { } });

        Assert.True(consumed);
        var rpc = BridgeFactory.LastRpc(sent);
        var error = rpc.GetProperty("error");
        // Scope violation → -32600 (InvalidRequest)
        Assert.Equal(-32600, error.GetProperty("code").GetInt32());
        Assert.Contains("scope", error.GetProperty("message").GetString()!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ToolsCall_OwnServer_ExecutesGate_AndResponds()
    {
        var sent = new List<string>();
        var gateResult = new GatedToolResult("answer: 42", false, true);
        var bridge = BridgeFactory.Create(TestEntry, sent,
            executeGated: (_, _, _) => Task.FromResult(gateResult),
            activeServerId: "myserver");

        BridgeFactory.Send(bridge, "tools/call",
            new { name = "mcp_myserver_calculator", arguments = new { x = 1 } });

        // HandleToolsCall fires a Task.Run — wait for it.
        await Task.Delay(200);

        Assert.NotEmpty(sent);
        var rpc = BridgeFactory.LastRpc(sent);
        Assert.True(rpc.TryGetProperty("result", out var resultEl));
        var content = resultEl.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Equal("answer: 42", content);
    }

    [Fact]
    public void UiMessage_MissingText_ReturnsError()
    {
        var sent = new List<string>();
        var bridge = BridgeFactory.Create(TestEntry, sent);
        bool consumed = BridgeFactory.Send(bridge, "ui/message", new { content = new { } });
        Assert.True(consumed);
        var rpc = BridgeFactory.LastRpc(sent);
        Assert.True(rpc.TryGetProperty("error", out _));
    }

    [Fact]
    public void UiMessage_LongText_IsTruncatedTo500Chars()
    {
        string? received = null;
        var sent = new List<string>();
        var bridge = BridgeFactory.Create(TestEntry, sent,
            submitMessage: txt => received = txt);
        var longText = new string('a', 700);
        BridgeFactory.Send(bridge, "ui/message", new { content = new { text = longText } });
        Assert.NotNull(received);
        Assert.Equal(500, received!.Length);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 5. ui/open-link scheme allow-list
// ─────────────────────────────────────────────────────────────────────────────

public sealed class OpenLinkSchemeTests
{
    private static readonly McpAppEntry Entry =
        new McpAppEntry("s", "t", "mcp_s_t", "ui://s/t");

    private static (bool consumed, string? openedUrl, string? errorMsg) Send(string url)
    {
        string? openedUrl = null;
        var sent = new List<string>();
        var bridge = BridgeFactory.Create(Entry, sent,
            openExternal: u => openedUrl = u);

        BridgeFactory.Send(bridge, "ui/open-link", new { url });

        string? errorMsg = null;
        if (sent.Count > 0)
        {
            var rpc = BridgeFactory.LastRpc(sent);
            if (rpc.TryGetProperty("error", out var err))
                errorMsg = err.GetProperty("message").GetString();
        }
        return (true, openedUrl, errorMsg);
    }

    [Theory]
    [InlineData("https://example.com/page")]
    [InlineData("http://example.com/page")]
    public void HttpAndHttps_AreAllowed(string url)
    {
        var (_, openedUrl, errorMsg) = Send(url);
        Assert.NotNull(openedUrl);
        Assert.Null(errorMsg);
    }

    [Theory]
    [InlineData("ftp://files.example.com/file.txt")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    public void NonHttpSchemes_AreRejected(string url)
    {
        var (_, openedUrl, errorMsg) = Send(url);
        Assert.Null(openedUrl);
        Assert.NotNull(errorMsg);
        Assert.Contains("http", errorMsg!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingUrl_ReturnsError()
    {
        var sent = new List<string>();
        var bridge = BridgeFactory.Create(Entry, sent);
        BridgeFactory.Send(bridge, "ui/open-link", new { });
        var rpc = BridgeFactory.LastRpc(sent);
        Assert.True(rpc.TryGetProperty("error", out _));
    }
}
