using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// END-TO-END coverage of C3c item 2 (turn-scoped batch approval for confirmable FILE tools) through the
/// REAL <see cref="ReasoningOrchestrator"/> gate pipeline (mirrors <see cref="TaintFlagTests"/>'s harness
/// style). A scripted <see cref="Fakes.FakeLlmClient"/> drives the model side; a scripted
/// <see cref="ScriptedTrustGate"/> stands in for the confirm dialog — it records every
/// <see cref="ConfirmationRequest"/> it receives and, when told to, flips
/// <see cref="ConfirmationRequest.RememberChoice"/> before approving, exactly as the island's checkbox does.
///
/// <para>Proves: (1) a second call to the SAME confirmable tool THIS turn skips its dialog once the first
/// call's checkbox was checked; (2) the grant never crosses a turn boundary; (3) it never covers a
/// DIFFERENT tool; (4) a tainted turn asks every time and never even offers the checkbox — the taint
/// override applies to batch trust exactly as it does to session trust (C3c item 1).</para>
/// </summary>
public sealed class TurnBatchApprovalOrchestratorTests
{
    private const string Model = "claude-haiku-4-5";
    private static readonly JsonElement ObjSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement;

    /// <summary>A minimal STATIC-confirm tool standing in for a real FILE tool (delete_file/write_file):
    /// same confirm posture, zero real I/O, so these tests stay pure and fast.</summary>
    private sealed class FakeConfirmTool : ITool
    {
        public int ExecuteCount { get; private set; }

        public FakeConfirmTool(string name) => Descriptor = new(
            name, $"{name} (fake, always confirms).", ObjSchema, ToolTier.SystemCall,
            new CapabilityScope(
                RequiresConfirmation: true, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false));

        public ToolDescriptor Descriptor { get; }

        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default)
        {
            ExecuteCount++;
            return Task.FromResult(ToolResult.Ok(id, "ok"));
        }
    }

    /// <summary>Records every request; optionally flips RememberChoice (simulating a checked checkbox)
    /// before resolving APPROVE/DENY — exactly the two things the real confirm UI does.</summary>
    private sealed class ScriptedTrustGate : IConfirmationGate
    {
        private readonly bool _approve;
        private readonly bool _remember;
        public ScriptedTrustGate(bool approve, bool remember) { _approve = approve; _remember = remember; }

        public List<ConfirmationRequest> Requests { get; } = new();
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;

        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            if (_remember && request.RememberChoice is { } box)
                box.Value = true;
            _ = ConfirmationNeeded; // never raised — this fake resolves directly, like ConfirmationGateTests
            return Task.FromResult(_approve);
        }
    }

    private sealed class NoopSpendLimiter : ISpendLimiter
    {
        public decimal DailyCapUsd => 0m;
        public Task<bool> TryReserveAsync(decimal estimatedUsd, CancellationToken ct = default) => Task.FromResult(true);
        public Task CommitAsync(decimal actualUsd, CancellationToken ct = default) => Task.CompletedTask;
        public Task<decimal> SpentTodayAsync(CancellationToken ct = default) => Task.FromResult(0m);
    }

    private sealed class NullAudit : IAuditLog
    {
        public int Calls { get; private set; }
        public Task<long> AppendAsync(string a, string s, string h, string r, CancellationToken ct = default)
        { Calls++; return Task.FromResult((long)Calls); }
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult((long)Calls);
    }

    private sealed class PermissiveReadiness : ISafetyReadiness
    { public bool DangerousToolsEnabled => true; public string? BlockReason => null; }

    private sealed class StubReader : IUntrustedReader
    { public Task<string> ExtractStructuredAsync(string b, string w, CancellationToken ct = default) => Task.FromResult(b); }

    private static ReasoningOrchestrator Build(
        IConfirmationGate gate, IReadOnlyList<ITool> tools, out NullAudit audit,
        params Fakes.ScriptedResponse[] script)
    {
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        foreach (var t in tools) registry.Register(t);
        var llm = new Fakes.FakeLlmClient(script);
        audit = new NullAudit();
        return new ReasoningOrchestrator(
            llm, registry, new ConversationStore(), new StubReader(),
            audit, gate, new CapabilityEnforcer(), new NoopSpendLimiter(), new TrustPin(),
            new ReasoningOrchestratorOptions(Model, 512, "You are Axon.", 0.01m));
    }

    // ── (1) same tool, same turn: second call skips ────────────────────────────────────────────────────

    [Fact]
    public async Task SecondCall_SameTool_SkipsDialog_WhenRememberChecked()
    {
        var tool = new FakeConfirmTool("delete_file");
        var gate = new ScriptedTrustGate(approve: true, remember: true);
        var orch = Build(gate, new ITool[] { tool }, out NullAudit audit,
            Fakes.FakeLlmClient.ToolUse("tu1", "delete_file", "{}"),
            Fakes.FakeLlmClient.ToolUse("tu2", "delete_file", "{}"),
            Fakes.FakeLlmClient.Text("done"));

        string final = await orch.RunAsync("delete two files", null, default);

        Assert.Equal("done", final);
        Assert.Equal(2, tool.ExecuteCount);                 // BOTH calls actually ran
        Assert.Single(gate.Requests);                       // the dialog was asked only ONCE
        Assert.True(gate.Requests[0].OfferBatchTrust);       // the checkbox was offered
        Assert.NotNull(gate.Requests[0].RememberChoice);

        // Every dispatch/outcome for BOTH calls is recorded (2 tools × 2 rows = 4), PLUS one first-class
        // confirm.granted row (W5) for the ONE call that actually hit the confirmation dialog — the second,
        // batch-trust-skipped call resolves no gate, so it emits no confirm row. Total = 5.
        Assert.Equal(5, audit.Calls);
    }

    // ── (2) never spans a turn ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task NextTurn_AsksAgain_EvenAfterBatchApprovalLastTurn()
    {
        var tool = new FakeConfirmTool("delete_file");
        var gate = new ScriptedTrustGate(approve: true, remember: true);
        var orch = Build(gate, new ITool[] { tool }, out _,
            Fakes.FakeLlmClient.ToolUse("tu1", "delete_file", "{}"),
            Fakes.FakeLlmClient.ToolUse("tu2", "delete_file", "{}"),
            Fakes.FakeLlmClient.Text("done with turn one"),
            Fakes.FakeLlmClient.ToolUse("tu3", "delete_file", "{}"),
            Fakes.FakeLlmClient.Text("done with turn two"));

        await orch.RunAsync("delete two files", null, default);
        Assert.Single(gate.Requests); // turn 1: batch trust covered the second call

        await orch.RunAsync("delete one more file", null, default);
        Assert.Equal(2, gate.Requests.Count); // turn 2: asked again — no cross-turn bleed
    }

    // ── (3) never covers a different tool ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task DifferentTool_StillAsks_EvenAfterBatchApprovalThisTurn()
    {
        var deleteTool = new FakeConfirmTool("delete_file");
        var writeTool = new FakeConfirmTool("write_file");
        var gate = new ScriptedTrustGate(approve: true, remember: true);
        var orch = Build(gate, new ITool[] { deleteTool, writeTool }, out _,
            Fakes.FakeLlmClient.ToolUse("tu1", "delete_file", "{}"),
            Fakes.FakeLlmClient.ToolUse("tu2", "write_file", "{}"),
            Fakes.FakeLlmClient.Text("done"));

        await orch.RunAsync("delete then write", null, default);

        Assert.Equal(2, gate.Requests.Count); // a DIFFERENT tool name always asks
        Assert.Equal("delete_file", gate.Requests[0].ToolName);
        Assert.Equal("write_file", gate.Requests[1].ToolName);
    }

    // ── (4) a tainted turn never offers or honors the batch checkbox ──────────────────────────────────────

    [Fact]
    public async Task TaintedTurn_NeverOffersBatchTrust_AndAsksEveryCall()
    {
        var tool = new FakeConfirmTool("delete_file");
        var gate = new ScriptedTrustGate(approve: true, remember: true);
        var orch = Build(gate, new ITool[] { tool }, out _,
            Fakes.FakeLlmClient.ToolUse("tu1", "delete_file", "{}"),
            Fakes.FakeLlmClient.ToolUse("tu2", "delete_file", "{}"),
            Fakes.FakeLlmClient.Text("done"));
        try
        {
            TurnContext.SeedUntrustedForNextTurn(); // this turn starts already tainted
            await orch.RunAsync("delete two files while tainted", null, default);

            Assert.Equal(2, gate.Requests.Count); // asked BOTH times — taint disables the batch skip entirely
            Assert.All(gate.Requests, r => Assert.False(r.OfferBatchTrust));
            Assert.All(gate.Requests, r => Assert.Null(r.RememberChoice));
        }
        finally { TurnContext.SetReadUntrusted(false); }
    }
}
