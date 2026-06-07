using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers Batch-3 hard-turn escalation in <see cref="ReasoningOrchestrator"/>: a turn still running tools at the
/// 3rd model generation switches from the cheap router model to the configured <c>EscalationModel</c> (Opus) for
/// the rest of the turn; simple turns and a disabled escalation stay entirely on the router model. Asserted by
/// the <c>Model</c> on each request the scripted fake received. Fully offline.
/// </summary>
public sealed class ModelEscalationTests
{
    private const string Router = "claude-haiku-4-5";
    private const string Strong = "claude-opus-4-8";
    private static readonly JsonElement ObjSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement;

    private sealed class FixedKey : IAppKeyProvider
    {
        public byte[] GetAuditHmacKey() { var k = new byte[32]; for (int i = 0; i < 32; i++) k[i] = (byte)(0x42 + i); return k; }
    }
    private sealed class PermissiveReadiness : ISafetyReadiness { public bool DangerousToolsEnabled => true; public string? BlockReason => null; }
    private sealed class StubReader : IUntrustedReader { public Task<string> ExtractStructuredAsync(string b, string w, CancellationToken ct = default) => Task.FromResult(""); }
    private sealed class YesGate : IConfirmationGate
    {
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
        public Task<bool> RequestAsync(ConfirmationRequest r, CancellationToken ct = default) { _ = ConfirmationNeeded; return Task.FromResult(true); }
    }
    private sealed class NoopTool : ITool
    {
        public ToolDescriptor Descriptor { get; } =
            new("noop", "noop.", ObjSchema, ToolTier.ReadOnlyPerception, CapabilityScope.ReadOnly());
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default)
            => Task.FromResult(ToolResult.Ok(id, "ok"));
    }

    private static (Fakes.FakeLlmClient llm, ReasoningOrchestrator orch, AxonDatabase db, string dir) Build(string? escalationModel)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-esc-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKey();
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        registry.Register(new NoopTool());

        // Two tool rounds (forces the loop to a 3rd generation), then end_turn.
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "noop", "{}"),
            Fakes.FakeLlmClient.ToolUse("tu_2", "noop", "{}"),
            Fakes.FakeLlmClient.Text("done"));

        var orch = new ReasoningOrchestrator(
            llm, registry, new ConversationStore(), new StubReader(),
            new SqliteAuditLog(db, key), new YesGate(), new CapabilityEnforcer(),
            new SpendLimiter(db, key, 5m), new TrustPin(),
            new ReasoningOrchestratorOptions(Router, 512, "You are Axon.", 0.01m, EscalationModel: escalationModel));
        return (llm, orch, db, dir);
    }

    private static void CleanUp(AxonDatabase db, string dir)
    {
        db.Dispose();
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task HardTurn_EscalatesToStrongModel_OnThirdGeneration()
    {
        var (llm, orch, db, dir) = Build(escalationModel: Strong);
        try
        {
            string reply = await orch.RunAsync("do a hard thing", null, default);
            Assert.Equal("done", reply);

            var models = llm.ReceivedRequests.Select(r => r.Model).ToArray();
            Assert.Equal(3, models.Length);
            Assert.Equal(Router, models[0]); // round 0 — cheap
            Assert.Equal(Router, models[1]); // round 1 — cheap
            Assert.Equal(Strong, models[2]); // round 2 — escalated (still going after 2 tool rounds)
        }
        finally { CleanUp(db, dir); }
    }

    [Fact]
    public async Task Disabled_StaysOnRouterModel_EveryRound()
    {
        var (llm, orch, db, dir) = Build(escalationModel: null);
        try
        {
            await orch.RunAsync("do a hard thing", null, default);
            Assert.All(llm.ReceivedRequests, r => Assert.Equal(Router, r.Model));
        }
        finally { CleanUp(db, dir); }
    }

    [Fact]
    public async Task EveryRequest_DisablesParallelToolUse()
    {
        // Tool calls are forced SEQUENTIAL: a parallel tool-use round produced follow-up requests with tool_use
        // blocks missing their tool_result blocks (live BadRequest). Each request must disable parallel tool use.
        var (llm, orch, db, dir) = Build(escalationModel: null);
        try
        {
            await orch.RunAsync("do a hard thing", null, default);
            Assert.NotEmpty(llm.ReceivedRequests);
            Assert.All(llm.ReceivedRequests, r => Assert.True(r.DisableParallelToolUse));
        }
        finally { CleanUp(db, dir); }
    }
}
