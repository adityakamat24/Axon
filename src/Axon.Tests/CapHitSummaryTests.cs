using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers WORKSTREAM A2 (round-cap honesty + orchestrator log truthfulness) in
/// <see cref="ReasoningOrchestrator"/>: when <see cref="ReasoningOrchestrator.MaxRounds"/> is exhausted with
/// nothing honest to say (no trailing text, no board shown), the loop issues exactly ONE extra tools-off model
/// call asking what actually finished/remains, and that reply becomes the turn's text (spoken AND stored in
/// history) instead of a canned line that falsely promises automatic resumption; if that extra call itself
/// fails, an honest fallback naming the last tool that ran is used (and stored) instead. Also covers the
/// previously-silent <c>OnAfterToolResult</c> annotation exception now being logged rather than vanishing.
/// Fully offline (scripted <see cref="Fakes.FakeLlmClient"/> + the real §12 safety substrate on a temp DB).
///
/// PARALLELIZATION DISABLED (same containment as IslandVisualTimingCollection /
/// CompanionStateMatrixCollection): the log-label assertions here read the SHARED static test-host log file
/// (%TEMP%\axon-test.log) with File.ReadAllText while parallel test classes concurrently AppendAllText the
/// same file — a contention race that flaked three separate full-suite gates while passing 3/3 standalone
/// every time. Serializing the collection removes the concurrent writers during the read.
/// </summary>
[Collection(CapHitSummaryCollection.Name)]
public sealed class CapHitSummaryTests
{
    private const string Model = "claude-haiku-4-5";
    private static readonly JsonElement ObjSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement;

    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        public byte[] GetAuditHmacKey()
        {
            var k = new byte[32];
            for (int i = 0; i < k.Length; i++) k[i] = (byte)(0x42 + i);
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

    /// <summary>A trivial always-succeeds read-only tool, used to chain the loop through every round.</summary>
    private sealed class NoopTool : ITool
    {
        public NoopTool(string name = "noop") =>
            Descriptor = new(name, $"{name} tool.", ObjSchema, ToolTier.ReadOnlyPerception, CapabilityScope.ReadOnly());
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default) =>
            Task.FromResult(ToolResult.Ok(id, "ok"));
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

    private static Harness NewHarness(ILlmClient llm, ITool tool, ReasoningOrchestratorOptions? options = null)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-caphit-test-" + Guid.NewGuid().ToString("N"));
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
            options ?? new ReasoningOrchestratorOptions(Model, 512, "You are Axon.", 0.01m));

        return new Harness { Orchestrator = orchestrator, Store = store, Db = db, Dir = dir };
    }

    /// <summary>Scripts exactly <see cref="ReasoningOrchestrator.MaxRounds"/> tool_use rounds against "noop".</summary>
    private static List<Fakes.ScriptedResponse> FullRoundsOfNoop()
    {
        var responses = new List<Fakes.ScriptedResponse>(ReasoningOrchestrator.MaxRounds);
        for (int i = 0; i < ReasoningOrchestrator.MaxRounds; i++)
            responses.Add(Fakes.FakeLlmClient.ToolUse($"tu_{i}", "noop", "{}"));
        return responses;
    }

    // ── Fix 1: honest cap-hit summary call ──────────────────────────────────────────

    [Fact]
    public async Task RoundCap_NoTextNoBoard_IssuesOneConstrainedSummaryCall_ItsTextBecomesTheReply()
    {
        var responses = FullRoundsOfNoop();
        responses.Add(Fakes.FakeLlmClient.Text("I created the skill file but haven't registered it yet."));
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm, new NoopTool());

        string final = await h.Orchestrator.RunAsync("build me a whole workflow", null, default);

        // The extra call's own text is the reply — not the old canned "ask me once more" apology.
        Assert.Equal("I created the skill file but haven't registered it yet.", final);
        Assert.DoesNotContain("ask me once more", final, StringComparison.OrdinalIgnoreCase);

        // Exactly ONE extra call beyond the MaxRounds tool rounds.
        Assert.Equal(ReasoningOrchestrator.MaxRounds + 1, llm.ReceivedRequests.Count);

        // The extra call never swaps models and disables tool use (tool_choice none) so it cannot restart the loop.
        var summaryRequest = llm.ReceivedRequests[^1];
        Assert.Equal(Model, summaryRequest.Model);
        Assert.Equal(ToolChoiceMode.None, summaryRequest.ToolChoice.Mode);

        // The reply is anchored in history so a follow-up ("keep going") has something concrete to resolve against.
        var lastAssistant = h.Store.Privileged.Last(t => t.Role == "assistant");
        Assert.Contains(lastAssistant.Blocks, b => b is TurnText t && t.Text == final);
    }

    [Fact]
    public async Task RoundCap_SummaryCallFails_FallsBackToHonestLine_NamingLastTool_NeverPromisingResumption()
    {
        // Exactly MaxRounds scripted responses: the (MaxRounds+1)-th StreamAsync call — the summary attempt —
        // finds nothing scripted and throws, exercising the fallback path deterministically and offline.
        var llm = new Fakes.FakeLlmClient(FullRoundsOfNoop());

        using var h = NewHarness(llm, new NoopTool());

        string final = await h.Orchestrator.RunAsync("build me a whole workflow", null, default);

        // Honest: names the last tool that ran, and does not promise automatic resumption.
        Assert.Contains("noop", final);
        Assert.Contains("ran out of steps", final, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ask me once more", final, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("I'll pick it up", final, StringComparison.OrdinalIgnoreCase);

        // The failed extra call was still attempted (recorded before it threw).
        Assert.Equal(ReasoningOrchestrator.MaxRounds + 1, llm.ReceivedRequests.Count);

        // The fallback is anchored in history too.
        var lastAssistant = h.Store.Privileged.Last(t => t.Role == "assistant");
        Assert.Contains(lastAssistant.Blocks, b => b is TurnText t && t.Text == final);
    }

    // ── Fix 2: the swallowed tool-result annotation exception is now logged ─────────

    [Fact]
    public async Task AnnotationException_IsLogged_NotSwallowedSilently_LoopContinuesUnaffected()
    {
        var tool = new NoopTool("list_files");
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "list_files", "{}"),
            Fakes.FakeLlmClient.Text("You have one file."));

        string marker = "boom-annotation-" + Guid.NewGuid().ToString("N");
        var options = new ReasoningOrchestratorOptions(
            Model, MaxTokens: 512, SystemPrompt: "You are Axon.", EstimatedUsdPerCall: 0.01m,
            OnAfterToolResult: (_, _) => throw new InvalidOperationException(marker));

        using var h = NewHarness(llm, tool, options);

        string final = await h.Orchestrator.RunAsync("what files do I have", null, default);

        // The failing annotation must not break the loop or alter the tool result it tried to augment.
        Assert.Equal("You have one file.", final);
        var result = h.Store.Privileged
            .SelectMany(t => t.Blocks).OfType<TurnToolResult>().Single();
        Assert.Equal("ok", result.Content);

        // ...and it must be LOGGED, not vanish without a trace.
        string logText = File.ReadAllText(Logger.LogFilePath);
        Assert.Contains(marker, logText);
    }

    // ── Fix 3: the untrusted-content log label reflects what actually happened ─────

    /// <summary>An untrusted-content, read-only tool that always returns the same fixed body.</summary>
    private sealed class UntrustedTool : ITool
    {
        private const string Body = "raw untrusted body";
        public UntrustedTool(string name) =>
            Descriptor = new(name, $"{name} tool.", ObjSchema, ToolTier.AppApi,
                CapabilityScope.ReadOnly(touchesUntrustedContent: true));
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default) =>
            Task.FromResult(ToolResult.Ok(id, Body, untrusted: true));
    }

    [Fact]
    public async Task UntrustedLogLabel_DistinguishesLoopDistillation_FromBoardSourceRawPath()
    {
        // Unique per-test tool names so the exact log line can be pinned down even with other test classes
        // logging concurrently (xUnit parallelizes across classes) — Contains() on a generic phrase alone
        // would be a false-green if some other test produced the same generic text independently.
        string loopToolName = "loop_untrusted_" + Guid.NewGuid().ToString("N");
        string boardToolName = "board_untrusted_" + Guid.NewGuid().ToString("N");
        var emptyArgs = JsonDocument.Parse("{}").RootElement;

        // Loop path (the model⇄tool loop): untrusted content is DISTILLED.
        var loopLlm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", loopToolName, "{}"),
            Fakes.FakeLlmClient.Text("done"));
        using (var loopHarness = NewHarness(loopLlm, new UntrustedTool(loopToolName)))
            await loopHarness.Orchestrator.RunAsync("look something up", null, default);

        // Board-source path: untrusted content is returned RAW — the distillation step never runs.
        using (var boardHarness = NewHarness(new Fakes.FakeLlmClient(), new UntrustedTool(boardToolName)))
            await boardHarness.Orchestrator.ExecuteBoardSourceAsync(boardToolName, emptyArgs, default);

        string logText = File.ReadAllText(Logger.LogFilePath);
        Assert.Contains($"[Tool] ✓ {loopToolName} (18 chars, untrusted→distilled)", logText);
        Assert.Contains($"[Tool] ✓ {boardToolName} (18 chars, untrusted→raw(board))", logText);
    }
}

/// <summary>
/// Marker collection for <see cref="CapHitSummaryTests"/>: <c>DisableParallelization</c> stops parallel test
/// classes from appending to the shared test-host log file while these tests read it (see class remarks).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CapHitSummaryCollection
{
    public const string Name = "cap-hit-summary-serial";
}
