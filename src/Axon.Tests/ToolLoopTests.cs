using System.Collections.Concurrent;
using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the MANUAL tool_use ⇄ tool_result loop in <see cref="ReasoningOrchestrator"/>
/// (AXON_PRD.md §8/§12) fully OFFLINE: a scripted <see cref="Axon.Tests.Fakes.FakeLlmClient"/>
/// drives the model side and the real §12 safety substrate (SqliteAuditLog on a temp DB,
/// CapabilityEnforcer, ConfirmationGate, SpendLimiter, TrustPin) runs the gate pipeline.
///
/// <para>Headline properties: a tool runs exactly once on the happy path and the final text equals
/// the model's end_turn text; the assistant turn echoes the tool_use block and the follow-up user
/// turn carries exactly one tool_result with the MATCHING id; two parallel tool_use blocks both run
/// and return in ONE user turn; a scope violation produces an is_error result WITHOUT executing the
/// tool; the confirmation gate denies/allows correctly; and each non-tool stop reason maps to the
/// right terminal text. Two audit appends (dispatch + outcome) bracket every executed tool.</para>
/// </summary>
public sealed class ToolLoopTests
{
    // ── Shared test fixtures ──────────────────────────────────────────────────────

    private const string Model = "claude-haiku-4-5";

    private static readonly JsonElement ObjectSchema =
        JsonDocument.Parse("""{"type":"object"}""").RootElement;

    private static ReasoningOrchestratorOptions Options() =>
        new(Model, MaxTokens: 1024, SystemPrompt: "You are Axon.", EstimatedUsdPerCall: 0.01m);

    /// <summary>Deterministic 32-byte HMAC key — reproducible, DPAPI-independent (mirrors AuditLogTests).</summary>
    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key;
        public FixedKeyProvider(byte seed = 0x42)
        {
            _key = new byte[32];
            for (int i = 0; i < _key.Length; i++) _key[i] = (byte)(seed + i);
        }
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    /// <summary>A fake tool that records every (id,input) it executes and returns scripted content.</summary>
    private sealed class RecordingTool : ITool
    {
        private readonly Func<string, JsonElement, ToolResult> _result;
        public RecordingTool(ToolDescriptor descriptor, Func<string, JsonElement, ToolResult>? result = null)
        {
            Descriptor = descriptor;
            _result = result ?? ((id, _) => ToolResult.Ok(id, "ok"));
        }
        public ToolDescriptor Descriptor { get; }
        public ConcurrentQueue<(string Id, string InputJson)> Calls { get; } = new();
        public int CallCount => Calls.Count;

        public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
        {
            Calls.Enqueue((toolUseId, input.GetRawText()));
            return Task.FromResult(_result(toolUseId, input));
        }
    }

    /// <summary>A reader that returns a fixed benign extract and records what it was asked to read.</summary>
    private sealed class RecordingReader : IUntrustedReader
    {
        private readonly string _extract;
        public RecordingReader(string extract) => _extract = extract;
        public ConcurrentQueue<string> SeenBodies { get; } = new();
        public Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default)
        {
            SeenBodies.Enqueue(rawBody);
            return Task.FromResult(_extract);
        }
    }

    /// <summary>An enforcer that throws <see cref="ScopeViolationException"/> for a named tool.</summary>
    private sealed class ThrowingEnforcer : ICapabilityEnforcer
    {
        private readonly string _toolToReject;
        public ThrowingEnforcer(string toolToReject) => _toolToReject = toolToReject;
        public void EnsureWithinScope(ToolDescriptor tool, JsonElement input)
        {
            if (tool.Name == _toolToReject)
                throw new ScopeViolationException($"path argument outside the declared scope for '{tool.Name}'");
        }
        public void EnsureScopeConsistent(ToolDescriptor tool) { }
    }

    /// <summary>A confirmation gate stub with a fixed yes/no answer (no UI).</summary>
    private sealed class StubGate : IConfirmationGate
    {
        private readonly bool _answer;
        public StubGate(bool answer) => _answer = answer;
        public int Requests { get; private set; }
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        {
            Requests++;
            _ = ConfirmationNeeded; // satisfy the interface event
            return Task.FromResult(_answer);
        }
    }

    private static ToolDescriptor ReadOnlyDescriptor(string name, bool requiresConfirmation = false) =>
        new(name, $"{name} tool.", ObjectSchema,
            requiresConfirmation ? ToolTier.AppApi : ToolTier.ReadOnlyPerception,
            new CapabilityScope(
                RequiresConfirmation: requiresConfirmation, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false));

    /// <summary>Builds an orchestrator over a temp-file audit DB; hands back the disposable harness.</summary>
    private sealed class Harness : IDisposable
    {
        public required ReasoningOrchestrator Orchestrator { get; init; }
        public required ConversationStore Store { get; init; }
        public required SqliteAuditLog Audit { get; init; }
        public required AxonDatabase Db { get; init; }
        public required string Dir { get; init; }

        public void Dispose()
        {
            Db.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true); }
            catch (IOException) { }
        }
    }

    private static Harness NewHarness(
        ILlmClient llm,
        IToolRegistry registry,
        IUntrustedReader? reader = null,
        ICapabilityEnforcer? enforcer = null,
        IConfirmationGate? gate = null,
        ISpendLimiter? spend = null)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-loop-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKeyProvider();
        var audit = new SqliteAuditLog(db, key);
        var store = new ConversationStore();

        var orchestrator = new ReasoningOrchestrator(
            llm,
            registry,
            store,
            reader ?? new RecordingReader("(no relevant info)"),
            audit,
            gate ?? new StubGate(true),
            enforcer ?? new CapabilityEnforcer(),
            spend ?? new SpendLimiter(db, key, dailyCapUsd: 5m),
            new TrustPin(),
            Options());

        return new Harness { Orchestrator = orchestrator, Store = store, Audit = audit, Db = db, Dir = dir };
    }

    /// <summary>A registry pre-loaded with the given tools (uses the real enforcer + permissive readiness).</summary>
    private sealed class PermissiveReadiness : ISafetyReadiness
    {
        public bool DangerousToolsEnabled => true;
        public string? BlockReason => null;
    }

    private static ToolRegistry RegistryWith(params ITool[] tools)
    {
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        foreach (var t in tools) registry.Register(t);
        return registry;
    }

    private static IReadOnlyList<TurnBlock> BlocksOfLastUserTurn(ConversationStore store) =>
        store.Privileged.Last(t => t.Role == "user").Blocks;

    // ── Board-rendering turns are never silent ─────────────────────────────────────

    [Fact]
    public async Task BoardShown_EmptyReply_FallsBackToSpokenHandoff()
    {
        // The model renders a board via show_view, then ends the turn with NO assistant text — exactly the
        // "give me my daily updates" failure where Axon drew the board but said nothing aloud. The orchestrator
        // must substitute a short spoken handoff so a voice turn is never dead air.
        var board = new RecordingTool(ReadOnlyDescriptor("show_view"),
            (id, _) => ToolResult.Ok(id, "Displayed the board on screen for the user."));
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "show_view",
                """{"spec":{"v":2,"title":"Daily Briefing","body":[{"t":"text","md":"hi"}]}}"""),
            Fakes.FakeLlmClient.Script().WithStopReason("end_turn").Build()); // end_turn carrying NO text
        using var h = NewHarness(llm, RegistryWith(board));

        string final = await h.Orchestrator.RunAsync("give me my daily updates", null, default);

        Assert.Equal(1, board.CallCount);
        Assert.Equal("Here's that on your screen.", final);
    }

    [Fact]
    public async Task NonBoardTurn_EmptyReply_StaysEmpty_NoSpuriousHandoff()
    {
        // The handoff is SPECIFIC to board turns: a non-board tool turn that ends with empty text must NOT
        // gain a spurious "on your screen" line.
        var tool = new RecordingTool(ReadOnlyDescriptor("list_files"), (id, _) => ToolResult.Ok(id, "a.txt"));
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "list_files", """{"glob":"*"}"""),
            Fakes.FakeLlmClient.Script().WithStopReason("end_turn").Build());
        using var h = NewHarness(llm, RegistryWith(tool));

        string final = await h.Orchestrator.RunAsync("list my files", null, default);

        Assert.True(string.IsNullOrEmpty(final));
    }

    // ── Happy path ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task HappyPath_ToolRunsOnce_FinalTextIsEndTurnText_TurnsAndAuditAreCorrect()
    {
        var tool = new RecordingTool(ReadOnlyDescriptor("list_files"),
            (id, _) => ToolResult.Ok(id, "a.txt\nb.txt"));
        var registry = RegistryWith(tool);

        // Use a non-path input field: the CapabilityEnforcer confines only recognized path-field
        // names (path/dir/file/…) and a read-only tool declares no FsRead root, so a path field would
        // (correctly) trip a scope violation. This test exercises the LOOP, not path confinement.
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "list_files", """{"glob":"*"}"""),
            Fakes.FakeLlmClient.Text("You have two files: a.txt and b.txt."));

        using var h = NewHarness(llm, registry);

        long auditBefore = await h.Audit.CountAsync();
        string final = await h.Orchestrator.RunAsync("what files do I have", null, default);

        // The tool executed exactly once.
        Assert.Equal(1, tool.CallCount);
        Assert.True(tool.Calls.TryPeek(out var call));
        Assert.Equal("tu_1", call.Id);

        // The FINAL returned text is response2's end_turn text.
        Assert.Equal("You have two files: a.txt and b.txt.", final);

        // The assistant turn echoed to Privileged contains the tool_use block (with the matching id).
        var assistantToolUse = h.Store.Privileged
            .Where(t => t.Role == "assistant")
            .SelectMany(t => t.Blocks)
            .OfType<TurnToolUse>()
            .ToList();
        Assert.Single(assistantToolUse);
        Assert.Equal("tu_1", assistantToolUse[0].Id);
        Assert.Equal("list_files", assistantToolUse[0].Name);

        // The next user turn (after the tool_use assistant turn) has exactly ONE tool_result, matching id.
        var toolResultTurn = h.Store.Privileged
            .First(t => t.Role == "user" && t.Blocks.Any(b => b is TurnToolResult));
        var results = toolResultTurn.Blocks.OfType<TurnToolResult>().ToList();
        Assert.Single(results);
        Assert.Equal("tu_1", results[0].ToolUseId);
        Assert.False(results[0].IsError);
        Assert.Equal("a.txt\nb.txt", results[0].Content);

        // Two audit appends bracketed the execute: a "dispatched" and an "ok".
        Assert.Equal(auditBefore + 2, await h.Audit.CountAsync());
        Assert.True(await h.Audit.VerifyChainAsync(), "audit chain must verify after the loop");
    }

    // ── Parallel tool use ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Parallel_TwoToolUseBlocks_BothExecute_OneUserTurnWithBothResults()
    {
        var toolA = new RecordingTool(ReadOnlyDescriptor("tool_a"), (id, _) => ToolResult.Ok(id, "A-out"));
        var toolB = new RecordingTool(ReadOnlyDescriptor("tool_b"), (id, _) => ToolResult.Ok(id, "B-out"));
        var registry = RegistryWith(toolA, toolB);

        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ParallelToolUse(
                ("tu_a", "tool_a", "{}"),
                ("tu_b", "tool_b", "{}")),
            Fakes.FakeLlmClient.Text("Done both."));

        using var h = NewHarness(llm, registry);

        string final = await h.Orchestrator.RunAsync("run both", null, default);

        Assert.Equal("Done both.", final);
        Assert.Equal(1, toolA.CallCount);
        Assert.Equal(1, toolB.CallCount);

        // Both tool_results came back in ONE user turn (not two).
        var resultTurns = h.Store.Privileged
            .Where(t => t.Role == "user" && t.Blocks.Any(b => b is TurnToolResult))
            .ToList();
        Assert.Single(resultTurns);

        var ids = resultTurns[0].Blocks.OfType<TurnToolResult>().Select(r => r.ToolUseId).ToHashSet();
        Assert.Equal(new HashSet<string> { "tu_a", "tu_b" }, ids);
    }

    // ── Scope violation: gate denies BEFORE execute ─────────────────────────────────

    [Fact]
    public async Task ScopeViolation_ProducesIsErrorResult_ToolNeverExecutes_LoopStillCompletes()
    {
        var tool = new RecordingTool(ReadOnlyDescriptor("read_file"), (id, _) => ToolResult.Ok(id, "secret"));
        var registry = RegistryWith(tool);

        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "read_file", """{"path":"C:\\etc\\passwd"}"""),
            Fakes.FakeLlmClient.Text("I couldn't read that file."));

        // Enforcer rejects this specific tool's invocation.
        using var h = NewHarness(llm, registry, enforcer: new ThrowingEnforcer("read_file"));

        string final = await h.Orchestrator.RunAsync("read passwd", null, default);

        // The loop completed and the model's follow-up text is returned.
        Assert.Equal("I couldn't read that file.", final);

        // The tool was NEVER executed.
        Assert.Equal(0, tool.CallCount);

        // The tool_result is an error carrying the scope-violation message.
        var result = BlocksOfLastUserTurn(h.Store).OfType<TurnToolResult>().Single();
        Assert.Equal("tu_1", result.ToolUseId);
        Assert.True(result.IsError);
        Assert.Contains("outside the declared scope", result.Content);
    }

    // ── Confirmation gate: deny / allow ─────────────────────────────────────────────

    [Fact]
    public async Task Confirmation_GateDenies_ToolNotExecuted_ResultIsDeclined()
    {
        var tool = new RecordingTool(ReadOnlyDescriptor("send_thing", requiresConfirmation: true),
            (id, _) => ToolResult.Ok(id, "sent"));
        var registry = RegistryWith(tool);

        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "send_thing", "{}"),
            Fakes.FakeLlmClient.Text("Okay, I won't send it."));

        var gate = new StubGate(answer: false);
        using var h = NewHarness(llm, registry, gate: gate);

        string final = await h.Orchestrator.RunAsync("send the thing", null, default);

        Assert.Equal("Okay, I won't send it.", final);
        Assert.Equal(1, gate.Requests);
        Assert.Equal(0, tool.CallCount);

        var result = BlocksOfLastUserTurn(h.Store).OfType<TurnToolResult>().Single();
        Assert.True(result.IsError);
        Assert.Equal("user declined", result.Content);
    }

    [Fact]
    public async Task Confirmation_GateApproves_ToolIsExecuted()
    {
        var tool = new RecordingTool(ReadOnlyDescriptor("send_thing", requiresConfirmation: true),
            (id, _) => ToolResult.Ok(id, "sent"));
        var registry = RegistryWith(tool);

        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "send_thing", "{}"),
            Fakes.FakeLlmClient.Text("Sent it."));

        var gate = new StubGate(answer: true);
        using var h = NewHarness(llm, registry, gate: gate);

        string final = await h.Orchestrator.RunAsync("send the thing", null, default);

        Assert.Equal("Sent it.", final);
        Assert.Equal(1, gate.Requests);
        Assert.Equal(1, tool.CallCount);

        var result = BlocksOfLastUserTurn(h.Store).OfType<TurnToolResult>().Single();
        Assert.False(result.IsError);
        Assert.Equal("sent", result.Content);
    }

    // ── Stop reasons ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task StopReason_EndTurn_ReturnsText()
    {
        var registry = RegistryWith();
        var llm = new Fakes.FakeLlmClient(Fakes.FakeLlmClient.Text("Hello there."));
        using var h = NewHarness(llm, registry);

        string final = await h.Orchestrator.RunAsync("hi", null, default);
        Assert.Equal("Hello there.", final);
    }

    [Fact]
    public async Task StopReason_MaxTokens_ReturnsPartialText()
    {
        var registry = RegistryWith();
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.Script().WithText("This is a partial").WithStopReason("max_tokens").Build());
        using var h = NewHarness(llm, registry);

        string final = await h.Orchestrator.RunAsync("hi", null, default);
        Assert.Equal("This is a partial", final);
    }

    [Fact]
    public async Task StopReason_Refusal_ReturnsSafeMessage()
    {
        var registry = RegistryWith();
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.Script().WithStopReason("refusal").Build());
        using var h = NewHarness(llm, registry);

        string final = await h.Orchestrator.RunAsync("do something bad", null, default);
        Assert.Equal("I'm sorry, I can't help with that.", final);
    }

    // ── Unknown tool ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UnknownTool_ProducesIsErrorResult_AndLoopContinues()
    {
        var registry = RegistryWith(); // nothing registered
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "no_such_tool", "{}"),
            Fakes.FakeLlmClient.Text("Sorry, that isn't available."));
        using var h = NewHarness(llm, registry);

        string final = await h.Orchestrator.RunAsync("call nonexistent", null, default);

        Assert.Equal("Sorry, that isn't available.", final);
        var result = BlocksOfLastUserTurn(h.Store).OfType<TurnToolResult>().Single();
        Assert.True(result.IsError);
        Assert.Contains("unknown tool", result.Content);
    }
}
