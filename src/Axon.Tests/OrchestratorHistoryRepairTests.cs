using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Regression for the conversation-history corruption that broke EVERY turn after a reply was truncated
/// mid-tool-call. When a model turn ends with <c>stop_reason == max_tokens</c> (or any terminating stop)
/// while it was still emitting a <c>tool_use</c> block, the stored assistant message carries that tool_use;
/// if it is left without a matching <c>tool_result</c>, the NEXT request fails with
/// "tool_use ids were found without tool_result blocks" and the conversation is dead until restart
/// (observed live: a teleprompter turn hit max_tokens, then "Can you launch it?" hard-failed with BadRequest).
/// The orchestrator now closes any dangling tool_use with a synthetic tool_result so history stays valid.
/// Fully offline (FakeLlmClient).
/// </summary>
public sealed class OrchestratorHistoryRepairTests
{
    private const string Router = "claude-haiku-4-5";
    private static readonly System.Text.Json.JsonElement ObjSchema =
        System.Text.Json.JsonDocument.Parse("""{"type":"object"}""").RootElement;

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
        public Task<ToolResult> ExecuteAsync(string id, System.Text.Json.JsonElement input, CancellationToken ct = default)
            => Task.FromResult(ToolResult.Ok(id, "ok"));
    }

    private static (Fakes.FakeLlmClient llm, ReasoningOrchestrator orch, ConversationStore store, AxonDatabase db, string dir) Build(
        params Fakes.ScriptedResponse[] script)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-histrepair-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKey();
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        registry.Register(new NoopTool());
        var store = new ConversationStore();
        var llm = new Fakes.FakeLlmClient(script);
        var orch = new ReasoningOrchestrator(
            llm, registry, store, new StubReader(),
            new SqliteAuditLog(db, key), new YesGate(), new CapabilityEnforcer(),
            new SpendLimiter(db, key, 5m), new TrustPin(),
            new ReasoningOrchestratorOptions(Router, 512, "You are Axon.", 0.01m));
        return (llm, orch, store, db, dir);
    }

    private static void CleanUp(AxonDatabase db, string dir)
    {
        db.Dispose();
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>Every tool_use id in the history must have a matching tool_result somewhere after it.</summary>
    private static void AssertNoDanglingToolUse(IReadOnlyList<Turn> messages)
    {
        var toolUseIds = new HashSet<string>();
        var toolResultIds = new HashSet<string>();
        foreach (Turn t in messages)
            foreach (TurnBlock b in t.Blocks)
            {
                if (b is TurnToolUse tu) toolUseIds.Add(tu.Id);
                else if (b is TurnToolResult tr) toolResultIds.Add(tr.ToolUseId);
            }
        var dangling = toolUseIds.Where(id => !toolResultIds.Contains(id)).ToArray();
        Assert.True(dangling.Length == 0, $"dangling tool_use id(s) with no tool_result: {string.Join(", ", dangling)}");
    }

    [Fact]
    public async Task MaxTokens_MidToolCall_ClosesDanglingToolUse_SoNextTurnSucceeds()
    {
        // Turn 1: the model emits some text + a tool_use, then the response is TRUNCATED (max_tokens) BEFORE the
        // tool runs. Turn 2: a normal end_turn reply — which must NOT fail on a corrupt history.
        var (llm, orch, store, db, dir) = Build(
            Fakes.FakeLlmClient.Script()
                .WithText("Let me build that for you")
                .WithToolUse("tu_dangle", "noop", "{}")
                .WithStopReason("max_tokens"),
            Fakes.FakeLlmClient.Text("All set."));
        try
        {
            string reply1 = await orch.RunAsync("make me a thing", null, default);
            Assert.Equal("Let me build that for you", reply1); // returns the truncated text

            // The dangling tool_use was closed with a synthetic tool_result, so the stored history is valid.
            AssertNoDanglingToolUse(store.Privileged);
            Assert.Contains(store.Privileged.SelectMany(t => t.Blocks).OfType<TurnToolResult>(),
                            r => r.ToolUseId == "tu_dangle");

            // Turn 2 proceeds normally (before the fix this is exactly where the live BadRequest crash happened).
            string reply2 = await orch.RunAsync("can you launch it?", null, default);
            Assert.Equal("All set.", reply2);

            // The history that carried into turn 2 has NO dangling tool_use (the closer paired every tool_use).
            // NOTE: the store is a faithful append log and DOES hold the synthetic user(tool_result) closer
            // followed by the user(transcript) — adjacency is normalized to alternating roles at the wire
            // boundary (BuildMessages → MessageNormalizer), covered by MessageNormalizerTests.
            AssertNoDanglingToolUse(llm.ReceivedRequests[^1].Messages);
        }
        finally { CleanUp(db, dir); }
    }

    [Fact]
    public async Task MaxTokens_NoToolUse_AddsNoSyntheticResult()
    {
        // Plain truncation with no tool_use must NOT inject a stray tool_result.
        var (llm, orch, store, db, dir) = Build(
            Fakes.FakeLlmClient.Script().WithText("This got cut off").WithStopReason("max_tokens"));
        try
        {
            string reply = await orch.RunAsync("ramble please", null, default);
            Assert.Equal("This got cut off", reply);
            Assert.Empty(store.Privileged.SelectMany(t => t.Blocks).OfType<TurnToolResult>());
        }
        finally { CleanUp(db, dir); }
    }

    [Fact]
    public async Task MaxTokens_EmptyText_ReturnsCutOffNotice_AndClosesToolUse()
    {
        // Truncated with ONLY a tool_use (no text): honest spoken notice + still no dangling tool_use.
        var (llm, orch, store, db, dir) = Build(
            Fakes.FakeLlmClient.Script().WithToolUse("tu_x", "noop", "{}").WithStopReason("max_tokens"));
        try
        {
            string reply = await orch.RunAsync("do it", null, default);
            Assert.Equal("(response was cut off before completing)", reply);
            AssertNoDanglingToolUse(store.Privileged);
        }
        finally { CleanUp(db, dir); }
    }
}
