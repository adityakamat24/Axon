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

        // The SAME server now returns a CHANGED description ⇒ hash mismatch ⇒ rug-pull. SetTools firing the
        // list_changed notification ALREADY drives a diff via McpHost's own fire-and-forget background path
        // (exactly what a real tools/list_changed notification would trigger) — a test must NOT ALSO call
        // DiffServerAsync explicitly for the same event: that redundant second diff used to race the
        // background one over the non-thread-safe ToolRegistry (intermittent "Collection was modified during
        // enumeration"). Wait for the single real diff's effect instead of adding a second one.
        adapter.SetTools(new[] { ("mytool", "TOTALLY different now.", false, false) });
        await McpHostTestHarness.WaitUntilAsync(() => consentSawChanged, TimeSpan.FromSeconds(2));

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
        // SetTools fires the list_changed notification (the connection drops its cache + re-lists), which
        // ALREADY drives a diff via McpHost's own fire-and-forget background path. Do NOT ALSO call
        // DiffServerAsync explicitly here — that redundant second diff used to race the background one over
        // the non-thread-safe ToolRegistry (intermittent "Collection was modified during enumeration"). Wait
        // for the single real diff's effect instead of adding a second one.
        adapter.SetTools(new[] { ("tool_b", "B.", true, false) });
        await McpHostTestHarness.WaitUntilAsync(() => registry.Descriptors.Any(d => d.Name.Contains("tool_b")), TimeSpan.FromSeconds(2));

        Assert.DoesNotContain(registry.Descriptors, d => d.Name.Contains("tool_a")); // vanished → removed
        Assert.Contains(registry.Descriptors, d => d.Name.Contains("tool_b"));       // new → consented + registered
    }

    // ── B2 defect 1: list_changed must be SCOPED to the server that fired it ──────────────────────

    [Fact]
    public async Task ListChanged_ScopedToFiringServer_NeverReEnumeratesOrTouchesOtherServer()
    {
        var store = new InMemoryMcpTrustStore();
        var (manager, adapters) = McpHostTestHarness.BuildMultiServerManager(new[] { "serverA", "serverB" }, store: store);
        adapters["serverA"].SetTools(new[] { ("tool_a_old", "A old.", true, false) });
        // serverB's tool is left PENDING (consent for it is deferred forever, decision=null below) so a
        // buggy GLOBAL re-diff would re-discover it as still-pending and re-invoke consent for it — a real
        // instance of "flapping unrelated servers mid-turn" (a spurious repeat consent/audit pass for a
        // server nothing happened to). Correct SCOPED diffing must never touch serverB again once serverA's
        // notification is the only thing that fired.
        adapters["serverB"].SetTools(new[] { ("tool_b", "B.", true, false) });

        var registry = McpHostTestHarness.Registry();
        var audit = new McpHostTestHarness.RecordingAudit();
        var consentCallsByServer = new Dictionary<string, int>(StringComparer.Ordinal);
        bool? Consent(McpConsentWindow.Payload payload)
        {
            consentCallsByServer[payload.ServerName] = consentCallsByServer.GetValueOrDefault(payload.ServerName) + 1;
            if (payload.ServerName == "serverA") return true;   // A: auto-approve
            return null;                                        // B: "no dialog shown" — stays pending forever
        }

        await using var host = new McpHost(manager, registry, audit, McpHostTestHarness.InlineMarshal,
            consent: Consent, status: _ => { });

        await host.SyncAsync();
        Assert.Contains(registry.Descriptors, d => d.Name.Contains("tool_a_old"));
        Assert.DoesNotContain(registry.Descriptors, d => d.Name.Contains("tool_b")); // B stayed pending — never registered

        int bConsentCallsBeforeDiff = consentCallsByServer.GetValueOrDefault("serverB");
        Assert.True(bConsentCallsBeforeDiff >= 1); // sanity: B WAS asked about once, during the initial sync

        // Drive DiffServerAsync("serverA") DIRECTLY — exactly what OnToolListChanged does when the REAL
        // MCP SDK delivers a tools/list_changed notification for serverA alone. (Deliberately NOT calling
        // adapters["serverA"].SetTools(...) here: on a live connection that would ALSO fire the production
        // event chain's own background Task.Run for the SAME server, racing this explicit call for no test
        // benefit — DiffServerAsync's scoping is exercised identically either way.)
        await host.DiffServerAsync("serverA", System.Threading.CancellationToken.None);

        // serverA is unaffected (nothing changed) — still registered.
        Assert.Contains(registry.Descriptors, d => d.Name.Contains("tool_a_old"));

        // serverB was NEVER re-diffed as a side effect of serverA's diff: its still-pending tool did NOT
        // trigger another round of consent. A diff for serverA must not re-enumerate, or re-run consent for,
        // any sibling server. (Vanished-tool unregistration for the FIRING server itself is covered by
        // ChangedHash_RugPull_Unregisters_AndReConsents and ListChanged_Diffing_RemovesVanished_AddsNew above,
        // which still pass unchanged under this scoped implementation.)
        Assert.Equal(bConsentCallsBeforeDiff, consentCallsByServer.GetValueOrDefault("serverB"));
    }

    // ── B2 defect 2a: registration order must be config order, regardless of connect-completion order ──

    [Fact]
    public async Task SyncAsync_RegistersInConfigDeclaredOrder_EvenWhenLaterServerConnectsFirst()
    {
        var store = new InMemoryMcpTrustStore();
        var connectGateForFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (manager, adapters) = McpHostTestHarness.BuildMultiServerManager(
            new[] { "first", "second" }, // mcp.json declaration order
            connectGates: new Dictionary<string, Task> { ["first"] = connectGateForFirst.Task },
            store: store);
        adapters["first"].SetTools(new[] { ("tool_first", "F.", true, false) });
        adapters["second"].SetTools(new[] { ("tool_second", "S.", true, false) });

        var registry = McpHostTestHarness.Registry();
        var audit = new McpHostTestHarness.RecordingAudit();
        await using var host = new McpHost(manager, registry, audit, McpHostTestHarness.InlineMarshal,
            consent: _ => true /* auto-approve everything */, status: _ => { });

        // Start the sync but do NOT await yet: "first"'s connect is gated (still pending), while "second"'s
        // connect+enumerate — kicked off CONCURRENTLY — has already run to completion underneath us.
        var syncTask = host.SyncAsync();

        // Proof that "second" resolved first but was NOT registered ahead of "first": nothing is in the
        // registry yet, even though second's underlying fetch is done — the COMMIT step (not just the
        // connect) is what's ordered.
        Assert.Empty(registry.Descriptors);

        // Now let "first" finish connecting.
        connectGateForFirst.SetResult();
        await syncTask;

        // Both ended up registered, and in mcp.json's declared order — "first" ahead of "second" — even
        // though "second" answered first. Registration order must be a function of config order alone, never
        // of which server's connect happened to resolve first (that is what keeps the tools+system prompt
        // prefix — and the prompt cache — stable ACROSS sessions, where the race outcome differs run to run).
        int idxFirst = IndexOfDescriptor(registry, "tool_first");
        int idxSecond = IndexOfDescriptor(registry, "tool_second");
        Assert.True(idxFirst >= 0 && idxSecond >= 0);
        Assert.True(idxFirst < idxSecond, $"expected tool_first (index {idxFirst}) before tool_second (index {idxSecond})");
    }

    private static int IndexOfDescriptor(ToolRegistry registry, string nameContains)
    {
        var list = registry.Descriptors;
        for (int i = 0; i < list.Count; i++)
            if (list[i].Name.Contains(nameContains, System.StringComparison.Ordinal))
                return i;
        return -1;
    }

    // ── B2 defect 2b: a server's tools register as ONE atomic batch, never a tool-by-tool trickle ──────

    [Fact]
    public async Task EachServers_TrustedTools_RegisterAsOneAtomicBatch_NeverPartial()
    {
        var store = new InMemoryMcpTrustStore();
        var (manager, adapters) = McpHostTestHarness.BuildMultiServerManager(new[] { "batchA", "batchB" }, store: store);
        adapters["batchA"].SetTools(new[] { ("tool_a1", "A1.", true, false), ("tool_a2", "A2.", true, false) });
        adapters["batchB"].SetTools(new[] { ("tool_b1", "B1.", true, false), ("tool_b2", "B2.", true, false) });

        var registry = McpHostTestHarness.Registry();
        var audit = new McpHostTestHarness.RecordingAudit();

        // Record, after EVERY marshalled mutation, how many of each server's tools are currently registered.
        // A batch registration means a server's count jumps straight from 0 to its full size in one step —
        // never lingers at a partial count (the tool-by-tool trickle defect 2b forbids).
        var aCounts = new List<int>();
        var bCounts = new List<int>();
        Task CountingMarshal(System.Action apply)
        {
            apply();
            aCounts.Add(registry.Descriptors.Count(d => d.Name.Contains("tool_a")));
            bCounts.Add(registry.Descriptors.Count(d => d.Name.Contains("tool_b")));
            return Task.CompletedTask;
        }

        await using var host = new McpHost(manager, registry, audit, CountingMarshal,
            consent: _ => true /* auto-approve everything */, status: _ => { });

        await host.SyncAsync();

        Assert.Equal(2, registry.Descriptors.Count(d => d.Name.Contains("tool_a")));
        Assert.Equal(2, registry.Descriptors.Count(d => d.Name.Contains("tool_b")));

        // Neither server's count was EVER observed at 1 — each went 0 -> 2 in a single marshalled step.
        Assert.DoesNotContain(1, aCounts);
        Assert.DoesNotContain(1, bCounts);
    }
}
