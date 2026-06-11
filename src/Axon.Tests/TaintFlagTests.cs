using System.Text.Json;
using Axon.Core;
using Axon.Execution;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers Batch-5 §12 untrusted-taint propagation: <see cref="TurnContext"/> flows the "this turn read external
/// content" flag from the orchestrator down into a tool's execution, and <c>run_powershell</c> surfaces it as a
/// prominent warning on its approval. Proves the orchestrator sets it after an untrusted tool result re-enters
/// the loop, and that a later tool sees it. Fully offline.
/// </summary>
public sealed class TaintFlagTests
{
    private const string Model = "claude-haiku-4-5";
    private static readonly JsonElement ObjSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement;

    // ── TurnContext round-trip ───────────────────────────────────────────────────
    [Fact]
    public void TurnContext_SetAndRead()
    {
        TurnContext.SetReadUntrusted(false);
        Assert.False(TurnContext.ReadUntrustedThisTurn);
        TurnContext.SetReadUntrusted(true);
        Assert.True(TurnContext.ReadUntrustedThisTurn);
        TurnContext.SetReadUntrusted(false); // leave clean
    }

    // ── Origin-taint seed (board route:message — MED #3) ─────────────────────────
    [Fact]
    public void TurnContext_Seed_IsConsumedOnce_ThenCleared()
    {
        Assert.False(TurnContext.ConsumeUntrustedSeed()); // no seed → false
        TurnContext.SeedUntrustedForNextTurn();
        Assert.True(TurnContext.ConsumeUntrustedSeed());  // seeded → true
        Assert.False(TurnContext.ConsumeUntrustedSeed()); // consuming cleared it — no bleed into a later turn
    }

    // ── run_powershell confirmation reflects the taint ───────────────────────────
    private sealed class CapturingGate : IConfirmationGate
    {
        public ConfirmationRequest? Captured { get; private set; }
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        { Captured = request; _ = ConfirmationNeeded; return Task.FromResult(false); } // deny → no execution needed
    }
    private sealed class NoopExecutor : ICodeExecutor
    {
        public Task<CodeRunResult> RunAsync(string script, CancellationToken ct = default)
            => Task.FromResult(new CodeRunResult(0, "", "", false));
    }
    private sealed class NullAudit : IAuditLog
    {
        public Task<long> AppendAsync(string a, string s, string h, string r, CancellationToken ct = default) => Task.FromResult(1L);
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult(0L);
    }

    private static JsonElement Json(string j) => JsonDocument.Parse(j).RootElement.Clone();

    [Fact]
    public async Task RunPowerShell_Confirmation_WarnsWhenTurnReadUntrusted()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-taint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var gate = new CapturingGate();
            var tool = new RunPowerShellTool(new NoopExecutor(), gate, new NullAudit(), dir, new[] { @"C:\Users\me" });

            TurnContext.SetReadUntrusted(true);
            await tool.ExecuteAsync("t1", Json("""{ "script": "Get-Date" }"""));
            Assert.NotNull(gate.Captured);
            Assert.Contains("external/web content", gate.Captured!.Detail);

            TurnContext.SetReadUntrusted(false);
            await tool.ExecuteAsync("t2", Json("""{ "script": "Get-Date" }"""));
            Assert.DoesNotContain("external/web content", gate.Captured!.Detail);
        }
        finally { TurnContext.SetReadUntrusted(false); try { Directory.Delete(dir, true); } catch { } }
    }

    // ── orchestrator propagates taint to a later tool ────────────────────────────
    private sealed class FixedKey : IAppKeyProvider
    { public byte[] GetAuditHmacKey() { var k = new byte[32]; for (int i = 0; i < 32; i++) k[i] = (byte)(0x42 + i); return k; } }
    private sealed class PermissiveReadiness : ISafetyReadiness { public bool DangerousToolsEnabled => true; public string? BlockReason => null; }
    private sealed class StubReader : IUntrustedReader { public Task<string> ExtractStructuredAsync(string b, string w, CancellationToken ct = default) => Task.FromResult("(distilled)"); }
    private sealed class YesGate : IConfirmationGate { public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded; public Task<bool> RequestAsync(ConfirmationRequest r, CancellationToken ct = default) { _ = ConfirmationNeeded; return Task.FromResult(true); } }

    private sealed class UntrustedTool : ITool
    {
        public ToolDescriptor Descriptor { get; } = new("read_thing", "reads.", ObjSchema, ToolTier.ReadOnlyPerception, CapabilityScope.ReadOnly(touchesUntrustedContent: true));
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default)
            => Task.FromResult(ToolResult.Ok(id, "raw external content", untrusted: true));
    }
    private sealed class SpyTool : ITool
    {
        public bool? SawTaint { get; private set; }
        public ToolDescriptor Descriptor { get; } = new("spy", "spy.", ObjSchema, ToolTier.ReadOnlyPerception, CapabilityScope.ReadOnly());
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default)
        { SawTaint = TurnContext.ReadUntrustedThisTurn; return Task.FromResult(ToolResult.Ok(id, "ok")); }
    }
    private sealed class NoopTool : ITool
    {
        public ToolDescriptor Descriptor { get; } = new("noop", "noop.", ObjSchema, ToolTier.ReadOnlyPerception, CapabilityScope.ReadOnly());
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default)
            => Task.FromResult(ToolResult.Ok(id, "ok"));
    }

    private static (ReasoningOrchestrator orch, AxonDatabase db, string dir) Build(params ITool[] tools)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-taint-orch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKey();
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        foreach (var t in tools) registry.Register(t);
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", tools[0].Descriptor.Name, "{}"),
            Fakes.FakeLlmClient.ToolUse("tu_2", tools[1].Descriptor.Name, "{}"),
            Fakes.FakeLlmClient.Text("done"));
        var orch = new ReasoningOrchestrator(
            llm, registry, new ConversationStore(), new StubReader(),
            new SqliteAuditLog(db, key), new YesGate(), new CapabilityEnforcer(),
            new SpendLimiter(db, key, 5m), new TrustPin(),
            new ReasoningOrchestratorOptions(Model, 512, "You are Axon.", 0.01m));
        return (orch, db, dir);
    }
    private static void CleanUp(AxonDatabase db, string dir)
    { db.Dispose(); SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch { } }

    [Fact]
    public async Task Orchestrator_TaintsTurn_AfterUntrustedRead_VisibleToLaterTool()
    {
        var spy = new SpyTool();
        var (orch, db, dir) = Build(new UntrustedTool(), spy); // round1 reads untrusted, round2 = spy
        try
        {
            await orch.RunAsync("read then act", null, default);
            Assert.True(spy.SawTaint); // the later tool saw the turn was tainted
        }
        finally { CleanUp(db, dir); }
    }

    [Fact]
    public async Task Orchestrator_NoTaint_WhenNothingUntrustedRead()
    {
        var spy = new SpyTool();
        var (orch, db, dir) = Build(spy, new NoopTool()); // round1 = spy FIRST (nothing untrusted before it)
        try
        {
            await orch.RunAsync("just act", null, default);
            Assert.False(spy.SawTaint);
        }
        finally { CleanUp(db, dir); }
    }

    // ── cond. 2: the CONFIRM card carries the taint banner for a dangerous action after untrusted read ──
    private sealed class CapturingApprovingGate : IConfirmationGate
    {
        public ConfirmationRequest? Captured { get; private set; }
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
        public Task<bool> RequestAsync(ConfirmationRequest r, CancellationToken ct = default)
        { Captured = r; _ = ConfirmationNeeded; return Task.FromResult(true); } // capture + approve so the turn proceeds
    }
    private sealed class DangerousActTool : ITool
    {
        public ToolDescriptor Descriptor { get; } = new("danger_act", "does a dangerous thing.", ObjSchema,
            ToolTier.SystemCall, new CapabilityScope(true, false, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false));
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default)
            => Task.FromResult(ToolResult.Ok(id, "done"));
    }

    private static (ReasoningOrchestrator orch, AxonDatabase db, string dir) BuildWithGate(
        IConfirmationGate gate, params ITool[] tools)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-taint-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKey();
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        foreach (var t in tools) registry.Register(t);
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", tools[0].Descriptor.Name, "{}"),
            Fakes.FakeLlmClient.ToolUse("tu_2", tools[1].Descriptor.Name, "{}"),
            Fakes.FakeLlmClient.Text("done"));
        var orch = new ReasoningOrchestrator(
            llm, registry, new ConversationStore(), new StubReader(),
            new SqliteAuditLog(db, key), gate, new CapabilityEnforcer(),
            new SpendLimiter(db, key, 5m), new TrustPin(),
            new ReasoningOrchestratorOptions(Model, 512, "You are Axon.", 0.01m));
        return (orch, db, dir);
    }

    [Fact]
    public async Task Orchestrator_ConfirmDetail_CarriesTaintBanner_AfterUntrustedRead()
    {
        var gate = new CapturingApprovingGate();
        // round1 reads untrusted → taint set; round2 = a confirming dangerous tool → its confirm must warn.
        var (orch, db, dir) = BuildWithGate(gate, new UntrustedTool(), new DangerousActTool());
        try
        {
            await orch.RunAsync("read then act", null, default);
            Assert.NotNull(gate.Captured);
            Assert.Contains("INFLUENCED BY EXTERNAL CONTENT", gate.Captured!.Detail);
        }
        finally { CleanUp(db, dir); }
    }

    [Fact]
    public async Task Orchestrator_ConfirmDetail_NoTaintBanner_WhenNothingUntrustedRead()
    {
        var gate = new CapturingApprovingGate();
        // A confirming tool FIRST (nothing untrusted before it) → no banner.
        var (orch, db, dir) = BuildWithGate(gate, new DangerousActTool(), new NoopTool());
        try
        {
            await orch.RunAsync("just act", null, default);
            Assert.NotNull(gate.Captured);
            Assert.DoesNotContain("INFLUENCED BY EXTERNAL CONTENT", gate.Captured!.Detail);
        }
        finally { CleanUp(db, dir); }
    }
}
