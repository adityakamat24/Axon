using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers WORKSTREAM W6's <see cref="ReasoningOrchestrator"/> cap-hit summary rewrite:
/// <list type="bullet">
///   <item>the rewritten <see cref="ReasoningOrchestrator.CapHitSummaryInstruction"/> asks the model to ANSWER
///   from what it gathered first, falling back to a status line only when it genuinely cannot;</item>
///   <item>a truncated summary reply (stop_reason == max_tokens) is retried EXACTLY once with the token budget
///   doubled;</item>
///   <item>a refused summary reply keeps the honest fallback rather than speaking the model's own refusal
///   text;</item>
///   <item>an empty (no-text) summary reply falls back exactly as before.</item>
/// </list>
/// Every scenario runs the tool loop against a tool OUTSIDE the safe read-only set (SystemCall tier) so the
/// W6 adaptive round budget never extends the turn past <see cref="ReasoningOrchestrator.MaxRounds"/> — the
/// cap-hit path is reached deterministically at exactly <see cref="ReasoningOrchestrator.MaxRounds"/> rounds.
/// Fully offline (scripted <see cref="Fakes.FakeLlmClient"/> + the real §12 safety substrate on a temp DB).
/// </summary>
public sealed class CapHitSummaryRetryTests
{
    private const string Model = "claude-haiku-4-5";
    private static readonly JsonElement ObjSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement;

    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        public byte[] GetAuditHmacKey()
        {
            var k = new byte[32];
            for (int i = 0; i < k.Length; i++) k[i] = (byte)(0x77 + i);
            return k;
        }
    }

    private sealed class PermissiveReadiness : ISafetyReadiness
    {
        public bool DangerousToolsEnabled => true;
        public string? BlockReason => null;
    }

    private sealed class StubReader : IUntrustedReader
    {
        public Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default) =>
            Task.FromResult("(distilled)");
    }

    private sealed class YesGate : IConfirmationGate
    {
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
        public Task<bool> RequestAsync(ConfirmationRequest r, CancellationToken ct = default)
        { _ = ConfirmationNeeded; return Task.FromResult(true); }
    }

    /// <summary>A trivial always-succeeds tool OUTSIDE the safe read-only set (SystemCall tier) — never
    /// eligible for the W6 adaptive round-budget extension, so the round count stays deterministic.</summary>
    private sealed class MutatingTool : ITool
    {
        public MutatingTool(string name = "mutate_thing") =>
            Descriptor = new(name, $"{name} tool.", ObjSchema, ToolTier.SystemCall, CapabilityScope.ReadOnly());
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default) =>
            Task.FromResult(ToolResult.Ok(id, "done"));
    }

    private sealed class Harness : IDisposable
    {
        public required ReasoningOrchestrator Orchestrator { get; init; }
        public required ConversationStore Store { get; init; }
        public required AxonDatabase Db { get; init; }
        public required string Dir { get; init; }
        public void Dispose()
        {
            Db.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true); } catch (IOException) { }
        }
    }

    private static Harness NewHarness(ILlmClient llm, ITool tool)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-caphitretry-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKeyProvider();
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        registry.Register(tool);
        var store = new ConversationStore();

        var orchestrator = new ReasoningOrchestrator(
            llm, registry, store, new StubReader(),
            new SqliteAuditLog(db, key), new YesGate(), new CapabilityEnforcer(),
            new SpendLimiter(db, key, dailyCapUsd: 5m), new TrustPin(),
            new ReasoningOrchestratorOptions(Model, 512, "You are Axon.", 0.01m));

        return new Harness { Orchestrator = orchestrator, Store = store, Db = db, Dir = dir };
    }

    /// <summary>Scripts exactly <see cref="ReasoningOrchestrator.MaxRounds"/> tool_use rounds against "mutate_thing".</summary>
    private static List<Fakes.ScriptedResponse> FullRoundsOfMutating()
    {
        var responses = new List<Fakes.ScriptedResponse>(ReasoningOrchestrator.MaxRounds);
        for (int i = 0; i < ReasoningOrchestrator.MaxRounds; i++)
            responses.Add(Fakes.FakeLlmClient.ToolUse($"tu_{i}", "mutate_thing", "{}"));
        return responses;
    }

    // ── The rewritten instruction asks the model to answer first ───────────────────

    [Fact]
    public async Task CapHitInstruction_TellsTheModelToAnswerFirst_NotJustReportStatus()
    {
        var responses = FullRoundsOfMutating();
        responses.Add(Fakes.FakeLlmClient.Text("Here's the answer from what I gathered."));
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm, new MutatingTool());
        string final = await h.Orchestrator.RunAsync("do a long chain then answer", null, default);

        Assert.Equal("Here's the answer from what I gathered.", final);

        var summaryRequest = llm.ReceivedRequests[^1];
        string instructionBlock = summaryRequest.System[^1].Text;
        Assert.Contains("ANSWER IT now", instructionBlock, StringComparison.Ordinal);
        Assert.Equal(ReasoningOrchestrator.CapHitSummaryInstruction, instructionBlock);
    }

    [Fact]
    public async Task CapHitInstruction_FirstAttempt_UsesBaseMaxTokens()
    {
        var responses = FullRoundsOfMutating();
        responses.Add(Fakes.FakeLlmClient.Text("done"));
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm, new MutatingTool());
        await h.Orchestrator.RunAsync("go", null, default);

        var summaryRequest = llm.ReceivedRequests[^1];
        Assert.Equal(ReasoningOrchestrator.CapHitSummaryMaxTokens, summaryRequest.MaxTokens);
    }

    // ── max_tokens: retried exactly once, with the budget doubled ──────────────────

    [Fact]
    public async Task CapHitSummary_TruncatedReply_RetriesOnceWithDoubledMaxTokens_ThenSucceeds()
    {
        var responses = FullRoundsOfMutating();
        // First summary attempt: truncated (max_tokens). Second (the retry): a clean end_turn answer.
        responses.Add(Fakes.FakeLlmClient.Script().WithText("partial an").WithStopReason("max_tokens").Build());
        responses.Add(Fakes.FakeLlmClient.Text("The complete answer."));
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm, new MutatingTool());
        string final = await h.Orchestrator.RunAsync("go", null, default);

        Assert.Equal("The complete answer.", final);
        // MaxRounds tool rounds + 2 summary attempts (truncated, then the successful retry).
        Assert.Equal(ReasoningOrchestrator.MaxRounds + 2, llm.ReceivedRequests.Count);

        var firstAttempt = llm.ReceivedRequests[^2];
        var retryAttempt = llm.ReceivedRequests[^1];
        Assert.Equal(ReasoningOrchestrator.CapHitSummaryMaxTokens, firstAttempt.MaxTokens);
        Assert.Equal(ReasoningOrchestrator.CapHitSummaryMaxTokens * 2, retryAttempt.MaxTokens);

        // The truncated half-reply is never spoken or stored as the final answer.
        Assert.DoesNotContain("partial an", final);
    }

    [Fact]
    public async Task CapHitSummary_RetryAlsoTruncated_ReturnsWhateverTextTheRetryHad()
    {
        var responses = FullRoundsOfMutating();
        responses.Add(Fakes.FakeLlmClient.Script().WithText("first half").WithStopReason("max_tokens").Build());
        responses.Add(Fakes.FakeLlmClient.Script().WithText("still truncated but usable").WithStopReason("max_tokens").Build());
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm, new MutatingTool());
        string final = await h.Orchestrator.RunAsync("go", null, default);

        // NO third attempt — retry happens at most once — and a non-empty (even if truncated) reply is used
        // rather than discarded for the generic fallback.
        Assert.Equal(ReasoningOrchestrator.MaxRounds + 2, llm.ReceivedRequests.Count);
        Assert.Equal("still truncated but usable", final);
    }

    // ── refusal: honest fallback, never the model's own refusal text ───────────────

    [Fact]
    public async Task CapHitSummary_Refusal_KeepsHonestFallback_NeverSpeaksRefusalText()
    {
        var responses = FullRoundsOfMutating();
        responses.Add(Fakes.FakeLlmClient.Script()
            .WithText("I'm not going to do that.")
            .WithStopReason("refusal")
            .Build());
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm, new MutatingTool());
        string final = await h.Orchestrator.RunAsync("go", null, default);

        Assert.DoesNotContain("not going to do that", final);
        Assert.Contains("ran out of steps", final, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("mutate_thing", final);
        // No retry for a refusal (only max_tokens retries) — exactly one summary attempt.
        Assert.Equal(ReasoningOrchestrator.MaxRounds + 1, llm.ReceivedRequests.Count);
    }

    // ── empty text: honest fallback, exactly as before ──────────────────────────────

    [Fact]
    public async Task CapHitSummary_EmptyText_FallsBackToHonestLine()
    {
        var responses = FullRoundsOfMutating();
        responses.Add(Fakes.FakeLlmClient.Script().Build()); // no text, no tool uses ⇒ end_turn, empty text
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm, new MutatingTool());
        string final = await h.Orchestrator.RunAsync("go", null, default);

        Assert.Contains("ran out of steps", final, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ReasoningOrchestrator.MaxRounds + 1, llm.ReceivedRequests.Count);

        var lastAssistant = h.Store.Privileged.Last(t => t.Role == "assistant");
        Assert.Contains(lastAssistant.Blocks, b => b is TurnText t && t.Text == final);
    }
}
