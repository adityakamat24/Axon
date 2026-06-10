using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Axon.Core;
using Axon.Mcp;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

// ── Phase 3.3 + 3.4 offline coverage ────────────────────────────────────────────
// Consent flow (McpHost), startup non-blocking, list_changed diffing, config add/validate
// round-trip, ToolDescriptor additive default, and the BuildCreateParams defer/tool-search mapping.
// All offline: no real servers, no network, the FakeMcpClientAdapter from McpTests supplies tools.

// ─────────────────────────────────────────────────────────────────────────────
// 1. ToolDescriptor.DeferLoading — additive default
// ─────────────────────────────────────────────────────────────────────────────

public sealed class ToolDescriptorDeferDefaultTests
{
    private static JsonElement Schema => JsonDocument.Parse("{}").RootElement.Clone();

    [Fact]
    public void DeferLoading_DefaultsFalse_PositionalConstructionStillCompiles()
    {
        // The PRE-EXISTING positional shape (5 args, then DisableParallel) must keep compiling AND default
        // DeferLoading to false — proving the trailing param is purely additive.
        var d = new ToolDescriptor("t", "desc", Schema, ToolTier.AppApi, CapabilityScope.ReadOnly());
        Assert.False(d.DeferLoading);
        Assert.False(d.DisableParallel);
    }

    [Fact]
    public void DeferLoading_CanBeSetTrue()
    {
        var d = new ToolDescriptor("t", "desc", Schema, ToolTier.AppApi, CapabilityScope.ReadOnly(),
            DisableParallel: false, DeferLoading: true);
        Assert.True(d.DeferLoading);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 2. BuildCreateParams — defer_loading + tool-search mapping
// ─────────────────────────────────────────────────────────────────────────────

public sealed class McpDeferToolMappingTests
{
    private static JsonElement Schema(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static ToolDescriptor Tool(string name, bool defer) => new(
        Name: name,
        Description: $"{name} description",
        InputSchema: Schema("""{"type":"object","properties":{}}"""),
        Tier: ToolTier.AppApi,
        Scope: CapabilityScope.ReadOnly(),
        DisableParallel: false,
        DeferLoading: defer);

    private static LlmRequest Request(bool defer, params ToolDescriptor[] tools) => new(
        Model: "claude-opus-4-8",
        System: new[] { new SystemBlock("identity", CacheBreakpoint: true) },
        Tools: tools,
        Messages: new[] { Turn.User(new TurnText("hi")) },
        MaxTokens: 1024,
        DeferToolLoading: defer);

    private static Dictionary<string, JsonElement> Raw(object? tool)
    {
        // The raw JSON the SDK will serialize for this tool (FromRawUnchecked round-trips it).
        var json = JsonSerializer.Serialize(tool);
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) ?? new();
    }

    [Fact]
    public void DeferOff_NoSearchTool_NoDeferLoadingField()
    {
        var p = AnthropicLlmClient.BuildCreateParams(Request(defer: false, Tool("mcp_srv_a", defer: true), Tool("read_file", defer: false)));
        Assert.Equal(2, p.Tools!.Count); // exactly the two tools, no search tool prepended

        var raws = p.Tools.Select(u => Raw(u.Value)).ToList();
        Assert.Equal(new[] { "mcp_srv_a", "read_file" }, raws.Select(r => r["name"].GetString()));
        // No defer_loading wire field when defer is off (byte-identical to pre-feature).
        foreach (var r in raws)
            Assert.False(r.ContainsKey("defer_loading"));
    }

    [Fact]
    public void DeferOn_WithDeferredTool_PrependsSearchTool_AndSetsDeferLoading()
    {
        var p = AnthropicLlmClient.BuildCreateParams(Request(defer: true, Tool("read_file", defer: false), Tool("mcp_srv_a", defer: true)));
        Assert.Equal(3, p.Tools!.Count); // search tool + the two tools

        var raws = p.Tools.Select(u => Raw(u.Value)).ToList();

        // The FIRST tool is the server-side tool-search tool (regex variant), never deferred.
        Assert.Equal(AnthropicLlmClient.ToolSearchToolType, raws[0]["type"].GetString());
        Assert.Equal(AnthropicLlmClient.ToolSearchToolName, raws[0]["name"].GetString());
        Assert.False(raws[0].ContainsKey("defer_loading"));

        // read_file (not deferred) has no defer_loading; the MCP tool does.
        var readFile = raws.Single(r => r["name"].GetString() == "read_file");
        Assert.False(readFile.ContainsKey("defer_loading"));
        var mcp = raws.Single(r => r["name"].GetString() == "mcp_srv_a");
        Assert.True(mcp["defer_loading"].GetBoolean());
    }

    [Fact]
    public void DeferOn_ButNoDeferredTool_NoSearchTool()
    {
        // Nothing opted in ⇒ no search tool (and no all-deferred 400 risk).
        var p = AnthropicLlmClient.BuildCreateParams(Request(defer: true, Tool("read_file", defer: false)));
        Assert.Single(p.Tools!);
        Assert.Equal("read_file", Raw(p.Tools![0].Value)["name"].GetString());
    }

    [Fact]
    public void CountTokens_MirrorsDeferMapping()
    {
        var p = AnthropicLlmClient.BuildCountTokensParams(Request(defer: true, Tool("mcp_srv_a", defer: true)));
        // search tool + the one MCP tool
        Assert.Equal(2, p.Tools!.Count);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 3. McpToolBridge — bridged tools defer by default
// ─────────────────────────────────────────────────────────────────────────────

public sealed class McpBridgeDeferTests
{
    [Fact]
    public async Task BridgedTool_DeferLoadingIsTrue()
    {
        var (manager, _) = McpHostTestHarness.BuildManager(new[] { ("list_files", "Lists files.", true, false) });
        var (_, pending) = await manager.GetAvailableToolsAsync();
        Assert.Single(pending);
        Assert.True(pending[0].Tool.Descriptor.DeferLoading);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 4. McpConfig.ParseAddSnippet — add/validate round-trip (three shapes)
// ─────────────────────────────────────────────────────────────────────────────

public sealed class McpAddSnippetTests
{
    [Fact]
    public void FullConfig_Parsed()
    {
        var cfg = McpConfig.ParseAddSnippet("""{"mcpServers":{"e":{"command":"npx","args":["-y","s"]}}}""");
        Assert.Single(cfg.Servers);
        Assert.Equal("e", cfg.Servers[0].Name);
        Assert.Equal("npx", cfg.Servers[0].Command);
    }

    [Fact]
    public void BareServerMap_Parsed()
    {
        var cfg = McpConfig.ParseAddSnippet("""{"e":{"command":"npx"},"r":{"url":"https://x.example.com/mcp"}}""");
        Assert.Equal(2, cfg.Servers.Count);
        Assert.Contains(cfg.Servers, s => s.Name == "e" && s.ServerType == McpServerType.Stdio);
        Assert.Contains(cfg.Servers, s => s.Name == "r" && s.ServerType == McpServerType.Http);
    }

    [Fact]
    public void SingleEntry_UsesFallbackName()
    {
        var cfg = McpConfig.ParseAddSnippet("""{"command":"uvx","args":["mcp-server-fetch"]}""", fallbackName: "fetch");
        Assert.Single(cfg.Servers);
        Assert.Equal("fetch", cfg.Servers[0].Name);
        Assert.Equal("uvx", cfg.Servers[0].Command);
    }

    [Fact]
    public void InvalidJson_Throws() =>
        Assert.Throws<McpConfigException>(() => McpConfig.ParseAddSnippet("{not json"));

    [Fact]
    public void Empty_Throws() =>
        Assert.Throws<McpConfigException>(() => McpConfig.ParseAddSnippet("   "));

    [Fact]
    public void AddToManager_RoundTripsToConfig()
    {
        var (manager, _) = McpHostTestHarness.BuildManager(System.Array.Empty<(string, string, bool, bool)>());
        var snippet = McpConfig.ParseAddSnippet("""{"new":{"command":"node","args":["s.js"]}}""");
        // Persist to a temp path (not the real %APPDATA% mcp.json).
        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mcp_add_{System.Guid.NewGuid():N}.json");
        try
        {
            var names = manager.AddServers(snippet, tmp);
            Assert.Contains("new", names);
            Assert.Contains(manager.Servers, s => s.Name == "new");
            // The on-disk file round-trips back to the same entry.
            var reloaded = McpConfig.Load(tmp);
            Assert.Contains(reloaded.Servers, s => s.Name == "new" && s.Command == "node");
        }
        finally { try { System.IO.File.Delete(tmp); } catch { } }
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 5. McpHost — consent flow, startup non-blocking, list_changed diffing
// ─────────────────────────────────────────────────────────────────────────────

public sealed class McpHostConsentTests
{
    [Fact]
    public async Task Startup_Construction_DoesNotConnect()
    {
        // The host must NOT connect on construction — only StartInBackground/SyncAsync may. We assert this with
        // a connection factory that THROWS if invoked: constructing the host (and the manager) must not call it.
        var store = new InMemoryMcpTrustStore();
        bool connected = false;
        var manager = new McpManager(store, entry =>
        {
            connected = true;
            throw new System.InvalidOperationException("should not connect on construction");
        });
        manager.LoadConfigFromJson("""{"mcpServers":{"s":{"command":"npx"}}}""");

        await using var host = new McpHost(manager, McpHostTestHarness.Registry(), new McpHostTestHarness.RecordingAudit(),
            McpHostTestHarness.InlineMarshal, _ => true, _ => { });

        Assert.False(connected); // construction alone connected to nothing
    }

    [Fact]
    public async Task Pending_Then_Approve_Registers_AndPins()
    {
        var store = new InMemoryMcpTrustStore();
        var (manager, _) = McpHostTestHarness.BuildManager(new[] { ("get_data", "Gets data.", true, false) }, store);
        var registry = McpHostTestHarness.Registry();
        var audit = new McpHostTestHarness.RecordingAudit();

        await using var host = new McpHost(manager, registry, audit, McpHostTestHarness.InlineMarshal,
            consent: _ => true /* approve */, status: _ => { });

        await host.SyncAsync();

        // The bridged tool is now registered (name is mcp_<server>_<tool>).
        Assert.Contains(registry.Descriptors, d => d.Name.Contains("get_data"));
        // And it is pinned: a fresh enumeration returns it as TRUSTED (not pending).
        var (trusted, pending) = await manager.GetAvailableToolsAsync();
        Assert.Single(trusted);
        Assert.Empty(pending);
        // Consent decision was audited (approved).
        Assert.Contains(audit.Records, r => r.action.Contains("mcp_consent:approved"));
    }

    [Fact]
    public async Task Declined_DisablesServer_NothingRegistered()
    {
        // The harness redirects edit-persistence to a temp file, so the decline's SetEnabled never touches the
        // real mcp.json.
        var store = new InMemoryMcpTrustStore();
        var (manager, _) = McpHostTestHarness.BuildManager(new[] { ("get_data", "Gets data.", false, false) }, store);
        var registry = McpHostTestHarness.Registry();
        var audit = new McpHostTestHarness.RecordingAudit();

        await using var host = new McpHost(manager, registry, audit, McpHostTestHarness.InlineMarshal,
            consent: _ => false /* decline */, status: _ => { });

        await host.SyncAsync();

        Assert.DoesNotContain(registry.Descriptors, d => d.Name.Contains("get_data"));
        Assert.False(manager.FindServer("myserver")!.Enabled); // server disabled in config
        Assert.Contains(audit.Records, r => r.action.Contains("mcp_consent:declined"));
    }

    [Fact]
    public async Task ChangedHash_RugPull_Unregisters_AndReConsents()
    {
        var store = new InMemoryMcpTrustStore();
        // Pre-approve the tool with the ORIGINAL description hash so the first sync registers it trusted.
        string originalHash = McpTrustHash.Compute(
            "mytool", "Original.", JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone());
        store.Approve("myserver", "mytool", originalHash);

        var (manager, adapter) = McpHostTestHarness.BuildManagerWithAdapter(
            new[] { ("mytool", "Original.", false, false) }, store);
        var registry = McpHostTestHarness.Registry();
        var audit = new McpHostTestHarness.RecordingAudit();

        bool consentSawChanged = false;
        await using var host = new McpHost(manager, registry, audit, McpHostTestHarness.InlineMarshal,
            consent: payload => { consentSawChanged = payload.AnyChanged; return false; /* decline the re-consent */ },
            status: _ => { });

        // First sync: trusted under the original hash ⇒ registered, no consent.
        await host.SyncAsync();
        Assert.Contains(registry.Descriptors, d => d.Name.Contains("mytool"));

        // The SAME server now returns a CHANGED description ⇒ hash mismatch ⇒ rug-pull. A re-sync (as a
        // tools/list_changed would drive) must (a) un-register the live tool and (b) route it back through
        // consent, which the dialog is told carries a CHANGED tool.
        adapter.SetTools(new[] { ("mytool", "TOTALLY different now.", false, false) });
        await host.DiffServerAsync("myserver", System.Threading.CancellationToken.None);

        Assert.DoesNotContain(registry.Descriptors, d => d.Name.Contains("mytool")); // un-registered (rug-pull guard)
        Assert.True(consentSawChanged); // the consent dialog was told a tool changed
    }

    [Fact]
    public async Task ListChanged_Diffing_RemovesVanished_AddsNew()
    {
        var store = new InMemoryMcpTrustStore();
        // Pre-approve tool_a so it registers trusted immediately; tool_b will arrive new after list_changed.
        var (manager, adapter) = McpHostTestHarness.BuildManagerWithAdapter(
            new[] { ("tool_a", "A.", true, false) }, store);
        // Pre-pin tool_a so it's trusted (skip the consent for it).
        var (_, pendingA) = await manager.GetAvailableToolsAsync();
        var a = pendingA.Single();
        manager.ApproveToolAsync(a.ServerName, a.ToolName, a.Hash);

        var registry = McpHostTestHarness.Registry();
        var audit = new McpHostTestHarness.RecordingAudit();
        await using var host = new McpHost(manager, registry, audit, McpHostTestHarness.InlineMarshal, _ => true, _ => { });
        await host.SyncAsync();
        Assert.Contains(registry.Descriptors, d => d.Name.Contains("tool_a"));

        // The server now REPLACES its tool list: tool_a vanishes, tool_b appears (auto-approved by consent).
        // SetTools fires the list_changed notification (the connection drops its cache + re-lists).
        adapter.SetTools(new[] { ("tool_b", "B.", true, false) });
        await host.DiffServerAsync("myserver", System.Threading.CancellationToken.None);

        Assert.DoesNotContain(registry.Descriptors, d => d.Name.Contains("tool_a")); // vanished → removed
        Assert.Contains(registry.Descriptors, d => d.Name.Contains("tool_b"));       // new → consented + registered
    }
}
