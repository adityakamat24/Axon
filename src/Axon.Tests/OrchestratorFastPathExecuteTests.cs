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
/// Covers <see cref="ReasoningOrchestrator.ExecuteToolGatedAsync"/> — the FAST PATH's single-tool execution
/// entry — fully OFFLINE. It must run one tool through the SAME §12 gate pipeline the LLM loop uses (the
/// single-source refactor), so the same properties hold: two audit rows (dispatched + ok) bracket a clean
/// execute; a scope violation is blocked BEFORE the tool runs; a confirmation-gate denial blocks; the
/// spend-cap path reserves+commits on success. Crucially it makes ZERO LLM calls — a <see cref="Fakes.FakeLlmClient"/>
/// with no scripted responses would THROW on any StreamAsync, so the tests passing proves the model was never
/// touched. It must also NOT mutate the conversation history (the caller owns coherence).
/// </summary>
public sealed class OrchestratorFastPathExecuteTests
{
    private const string Model = "claude-haiku-4-5";

    private static readonly JsonElement ObjectSchema =
        JsonDocument.Parse("""{"type":"object"}""").RootElement;

    private static readonly JsonElement EmptyArgs =
        JsonDocument.Parse("{}").RootElement;

    private static ReasoningOrchestratorOptions Options() =>
        new(Model, MaxTokens: 1024, SystemPrompt: "You are Axon.", EstimatedUsdPerCall: 0.01m);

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

    private sealed class RecordingTool : ITool
    {
        private readonly Func<string, JsonElement, ToolResult> _result;
        public RecordingTool(ToolDescriptor descriptor, Func<string, JsonElement, ToolResult>? result = null)
        {
            Descriptor = descriptor;
            _result = result ?? ((id, _) => ToolResult.Ok(id, "ok"));
        }
        public ToolDescriptor Descriptor { get; }
        public int CallCount { get; private set; }
        public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(_result(toolUseId, input));
        }
    }

    private sealed class ThrowingEnforcer : ICapabilityEnforcer
    {
        private readonly string _toolToReject;
        public ThrowingEnforcer(string toolToReject) => _toolToReject = toolToReject;
        public void EnsureWithinScope(ToolDescriptor tool, JsonElement input)
        {
            if (tool.Name == _toolToReject)
                throw new ScopeViolationException($"argument outside the declared scope for '{tool.Name}'");
        }
        public void EnsureScopeConsistent(ToolDescriptor tool) { }
    }

    private sealed class StubGate : IConfirmationGate
    {
        private readonly bool _answer;
        public StubGate(bool answer) => _answer = answer;
        public int Requests { get; private set; }
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        {
            Requests++;
            _ = ConfirmationNeeded;
            return Task.FromResult(_answer);
        }
    }

    /// <summary>A spend limiter that records reserve/commit calls and answers reserve with a fixed verdict.</summary>
    private sealed class RecordingSpend : ISpendLimiter
    {
        private readonly bool _allow;
        public RecordingSpend(bool allow) => _allow = allow;
        public int Reserves { get; private set; }
        public int Commits { get; private set; }
        public decimal DailyCapUsd => 5m;
        public Task<bool> TryReserveAsync(decimal estimatedUsd, CancellationToken ct = default)
        {
            Reserves++;
            return Task.FromResult(_allow);
        }
        public Task CommitAsync(decimal actualUsd, CancellationToken ct = default)
        {
            Commits++;
            return Task.CompletedTask;
        }
        public Task<decimal> SpentTodayAsync(CancellationToken ct = default) => Task.FromResult(0m);
    }

    private static ToolDescriptor Descriptor(
        string name, bool requiresConfirmation = false, bool spendsMoney = false) =>
        new(name, $"{name} tool.", ObjectSchema,
            requiresConfirmation || spendsMoney ? ToolTier.AppApi : ToolTier.ReadOnlyPerception,
            new CapabilityScope(
                RequiresConfirmation: requiresConfirmation, SpendsMoney: spendsMoney,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false));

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

    private sealed class Harness : IDisposable
    {
        public required ReasoningOrchestrator Orchestrator { get; init; }
        public required ConversationStore Store { get; init; }
        public required SqliteAuditLog Audit { get; init; }
        public required AxonDatabase Db { get; init; }
        public required Fakes.FakeLlmClient Llm { get; init; }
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
        IToolRegistry registry,
        ICapabilityEnforcer? enforcer = null,
        IConfirmationGate? gate = null,
        ISpendLimiter? spend = null)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-fp-exec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKeyProvider();
        var audit = new SqliteAuditLog(db, key);
        var store = new ConversationStore();
        // No scripted responses: ANY StreamAsync would throw, so a green test proves zero LLM calls.
        var llm = new Fakes.FakeLlmClient();

        var orchestrator = new ReasoningOrchestrator(
            llm, registry, store,
            new ThrowingReader(), // an untrusted read would throw — none of these tools return untrusted content
            audit,
            gate ?? new StubGate(true),
            enforcer ?? new CapabilityEnforcer(),
            spend ?? new SpendLimiter(db, key, dailyCapUsd: 5m),
            new TrustPin(),
            Options());

        return new Harness { Orchestrator = orchestrator, Store = store, Audit = audit, Db = db, Llm = llm, Dir = dir };
    }

    /// <summary>A reader that throws — proves the fast-path tools never hit the untrusted-isolation branch.</summary>
    private sealed class ThrowingReader : IUntrustedReader
    {
        public Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default) =>
            throw new InvalidOperationException("untrusted reader must not be called for fast-path tools");
    }

    // ── Happy path: two audit rows bracket the execute, content returned, no LLM call, no history touched ──

    [Fact]
    public async Task HappyPath_TwoAuditRows_ReturnsContent_NoLlmCall_NoHistory()
    {
        var tool = new RecordingTool(Descriptor("spotify_pause"), (id, _) => ToolResult.Ok(id, "Paused."));
        using var h = NewHarness(RegistryWith(tool));

        long before = await h.Audit.CountAsync();
        GatedToolResult result = await h.Orchestrator.ExecuteToolGatedAsync("spotify_pause", EmptyArgs, default);

        Assert.False(result.IsError);
        Assert.Equal("Paused.", result.Content);
        Assert.False(result.ContentIsUntrusted);
        Assert.Equal(1, tool.CallCount);

        // Two audit appends bracketed the execute (dispatched + ok), and the chain still verifies.
        Assert.Equal(before + 2, await h.Audit.CountAsync());
        Assert.True(await h.Audit.VerifyChainAsync());

        // ZERO LLM calls (the fake has no scripted responses; it would have thrown).
        Assert.Empty(h.Llm.ReceivedRequests);

        // The method MUST NOT touch conversation history (the caller owns coherence).
        Assert.Empty(h.Store.Privileged);
        Assert.Empty(h.Store.Untrusted);
    }

    // ── Scope violation: blocked BEFORE the tool runs, error result, no LLM call ──

    [Fact]
    public async Task ScopeViolation_BlocksExecution_ReturnsError()
    {
        var tool = new RecordingTool(Descriptor("launch_app"), (id, _) => ToolResult.Ok(id, "Opening."));
        using var h = NewHarness(RegistryWith(tool), enforcer: new ThrowingEnforcer("launch_app"));

        GatedToolResult result = await h.Orchestrator.ExecuteToolGatedAsync("launch_app", EmptyArgs, default);

        Assert.True(result.IsError);
        Assert.Contains("outside the declared scope", result.Content);
        Assert.Equal(0, tool.CallCount); // never executed
        Assert.Empty(h.Llm.ReceivedRequests);
    }

    // ── Confirmation gate denies: blocks, error result, tool not executed ──

    [Fact]
    public async Task GateDenies_BlocksExecution_ReturnsDeclinedError()
    {
        var tool = new RecordingTool(Descriptor("set_reminder", requiresConfirmation: true),
            (id, _) => ToolResult.Ok(id, "Reminder set."));
        var gate = new StubGate(answer: false);
        using var h = NewHarness(RegistryWith(tool), gate: gate);

        GatedToolResult result = await h.Orchestrator.ExecuteToolGatedAsync("set_reminder", EmptyArgs, default);

        Assert.True(result.IsError);
        Assert.Equal("user declined", result.Content);
        Assert.Equal(1, gate.Requests);
        Assert.Equal(0, tool.CallCount);
        Assert.Empty(h.Llm.ReceivedRequests);
    }

    [Fact]
    public async Task GateApproves_Executes()
    {
        var tool = new RecordingTool(Descriptor("set_reminder", requiresConfirmation: true),
            (id, _) => ToolResult.Ok(id, "Reminder set."));
        var gate = new StubGate(answer: true);
        using var h = NewHarness(RegistryWith(tool), gate: gate);

        GatedToolResult result = await h.Orchestrator.ExecuteToolGatedAsync("set_reminder", EmptyArgs, default);

        Assert.False(result.IsError);
        Assert.Equal("Reminder set.", result.Content);
        Assert.Equal(1, gate.Requests);
        Assert.Equal(1, tool.CallCount);
    }

    // ── Spend path: a money-spending tool reserves then commits on success ──

    [Fact]
    public async Task SpendsMoney_ReservesAndCommits_OnSuccess()
    {
        var tool = new RecordingTool(Descriptor("spotify_play", spendsMoney: true), (id, _) => ToolResult.Ok(id, "Playing."));
        var spend = new RecordingSpend(allow: true);
        using var h = NewHarness(RegistryWith(tool), spend: spend);

        GatedToolResult result = await h.Orchestrator.ExecuteToolGatedAsync("spotify_play", EmptyArgs, default);

        Assert.False(result.IsError);
        Assert.Equal(1, spend.Reserves);
        Assert.Equal(1, spend.Commits);
        Assert.Equal(1, tool.CallCount);
    }

    [Fact]
    public async Task SpendCapReached_BlocksExecution_NoCommit()
    {
        var tool = new RecordingTool(Descriptor("spotify_play", spendsMoney: true), (id, _) => ToolResult.Ok(id, "Playing."));
        var spend = new RecordingSpend(allow: false);
        using var h = NewHarness(RegistryWith(tool), spend: spend);

        GatedToolResult result = await h.Orchestrator.ExecuteToolGatedAsync("spotify_play", EmptyArgs, default);

        Assert.True(result.IsError);
        Assert.Equal("spend cap reached", result.Content);
        Assert.Equal(1, spend.Reserves);
        Assert.Equal(0, spend.Commits);
        Assert.Equal(0, tool.CallCount);
    }

    // ── Unknown tool: error result, audited, no LLM call ──

    [Fact]
    public async Task UnknownTool_ReturnsError()
    {
        using var h = NewHarness(RegistryWith()); // nothing registered

        GatedToolResult result = await h.Orchestrator.ExecuteToolGatedAsync("no_such_tool", EmptyArgs, default);

        Assert.True(result.IsError);
        Assert.Contains("unknown tool", result.Content);
        Assert.Empty(h.Llm.ReceivedRequests);
    }

    // ── A tool that returns an error propagates IsError (the fast path falls through to the LLM) ──

    [Fact]
    public async Task ToolReturnsError_PropagatesIsError()
    {
        var tool = new RecordingTool(Descriptor("spotify_play"),
            (id, _) => ToolResult.Error(id, "No active device."));
        using var h = NewHarness(RegistryWith(tool));

        GatedToolResult result = await h.Orchestrator.ExecuteToolGatedAsync("spotify_play", EmptyArgs, default);

        Assert.True(result.IsError);
        // A tool that RETURNS an error result keeps its own message verbatim (only a THROW is wrapped as "… failed: …").
        Assert.Equal("No active device.", result.Content);
        Assert.Equal(1, tool.CallCount);
    }
}
