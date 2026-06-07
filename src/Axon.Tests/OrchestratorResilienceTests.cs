using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the Batch-1 resilience hardening in <see cref="ReasoningOrchestrator"/>: a TRANSIENT LLM error is
/// retried (and recovers) while a non-transient one fails fast and a user-cancel is never retried; and a tool
/// that THROWS or HANGS becomes an error tool_result so the loop CONTINUES instead of aborting/freezing the turn.
/// Fully offline (scripted/flaky fake LLM + real §12 substrate on a temp DB).
/// </summary>
public sealed class OrchestratorResilienceTests
{
    private const string Model = "claude-haiku-4-5";

    private static readonly JsonElement ObjectSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement;

    private static ToolDescriptor ReadOnlyDesc(string name) =>
        new(name, $"{name} tool.", ObjectSchema, ToolTier.ReadOnlyPerception,
            CapabilityScope.ReadOnly());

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
        public Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default)
            => Task.FromResult("(distilled)");
    }

    /// <summary>An ILlmClient that throws on the first <c>failTimes</c> calls, then yields one end_turn text reply.</summary>
    private sealed class FlakyLlmClient : ILlmClient
    {
        private int _calls;
        private readonly int _failTimes;
        private readonly Func<Exception> _error;
        private readonly string _finalText;
        public FlakyLlmClient(int failTimes, Func<Exception> error, string finalText = "recovered")
        { _failTimes = failTimes; _error = error; _finalText = finalText; }
        public int Calls => _calls;

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            int n = Interlocked.Increment(ref _calls);
            if (n <= _failTimes)
                throw _error();
            yield return new ContentBlockStart(0, "text");
            yield return new TextDelta(_finalText);
            yield return new ContentBlockStop(0);
            yield return new MessageComplete("end_turn", new LlmUsage(1, 1, 0, 0));
            await Task.CompletedTask;
        }
        public Task<int> CountInputTokensAsync(LlmRequest request, CancellationToken ct = default) => Task.FromResult(10);
    }

    private sealed class ThrowingTool : ITool
    {
        public ThrowingTool(string name) => Descriptor = ReadOnlyDesc(name);
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default)
            => Task.FromException<ToolResult>(new InvalidOperationException("boom"));
    }

    private sealed class HangingTool : ITool
    {
        public HangingTool(string name) => Descriptor = ReadOnlyDesc(name);
        public ToolDescriptor Descriptor { get; }
        public async Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return ToolResult.Ok(id, "done");
        }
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

    private static Harness NewHarness(ILlmClient llm, params ITool[] tools)
        => NewHarness(llm, 120_000, tools);

    private static Harness NewHarness(ILlmClient llm, int toolTimeoutMs, params ITool[] tools)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-resil-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKeyProvider();
        var store = new ConversationStore();
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        foreach (var t in tools) registry.Register(t);

        var orchestrator = new ReasoningOrchestrator(
            llm, registry, store, new StubReader(),
            new SqliteAuditLog(db, key), new StubGateAlways(), new CapabilityEnforcer(),
            new SpendLimiter(db, key, dailyCapUsd: 5m), new TrustPin(),
            new ReasoningOrchestratorOptions(Model, 1024, "You are Axon.", 0.01m, ToolTimeoutMs: toolTimeoutMs));

        return new Harness { Orchestrator = orchestrator, Store = store, Db = db, Dir = dir };
    }

    private sealed class StubGateAlways : IConfirmationGate
    {
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        { _ = ConfirmationNeeded; return Task.FromResult(true); }
    }

    // ── Retry ──────────────────────────────────────────────────────────────────────
    [Fact]
    public async Task TransientError_IsRetried_AndRecovers()
    {
        var llm = new FlakyLlmClient(failTimes: 2, () => new HttpRequestException("503 overloaded"), "recovered");
        using var h = NewHarness(llm);
        string reply = await h.Orchestrator.RunAsync("hi", null, default);
        Assert.Equal("recovered", reply);
        Assert.Equal(3, llm.Calls); // 2 failures + 1 success
    }

    [Fact]
    public async Task NonTransientError_FailsFast_NotRetried()
    {
        var llm = new FlakyLlmClient(failTimes: 1, () => new Exception("HTTP 401 Unauthorized"));
        using var h = NewHarness(llm);
        await Assert.ThrowsAnyAsync<Exception>(() => h.Orchestrator.RunAsync("hi", null, default));
        Assert.Equal(1, llm.Calls); // no retry on auth error
    }

    [Fact]
    public async Task UserCancel_IsNotRetried_AndDoesNotCallLlm()
    {
        var llm = new FlakyLlmClient(failTimes: 5, () => new HttpRequestException("503"));
        using var h = NewHarness(llm);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Orchestrator.RunAsync("hi", null, cts.Token));
        Assert.Equal(0, llm.Calls); // pre-cancelled ⇒ the LLM is never called
    }

    // ── Tool failure isolation ───────────────────────────────────────────────────────
    [Fact]
    public async Task ThrowingTool_BecomesErrorResult_LoopContinues()
    {
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "boom_tool", "{}"),
            Fakes.FakeLlmClient.Text("handled the failure"));
        using var h = NewHarness(llm, new ThrowingTool("boom_tool"));

        string reply = await h.Orchestrator.RunAsync("do it", null, default);

        Assert.Equal("handled the failure", reply); // the throw did NOT abort the turn
        var toolResult = h.Store.Privileged
            .SelectMany(t => t.Blocks).OfType<TurnToolResult>().Single();
        Assert.True(toolResult.IsError);
        Assert.Contains("boom_tool failed", toolResult.Content);
    }

    [Fact]
    public async Task HangingTool_TimesOut_LoopContinues()
    {
        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "hang_tool", "{}"),
            Fakes.FakeLlmClient.Text("moved on after timeout"));
        using var h = NewHarness(llm, toolTimeoutMs: 200, tools: new ITool[] { new HangingTool("hang_tool") });

        string reply = await h.Orchestrator.RunAsync("do it", null, default);

        Assert.Equal("moved on after timeout", reply);
        var toolResult = h.Store.Privileged
            .SelectMany(t => t.Blocks).OfType<TurnToolResult>().Single();
        Assert.True(toolResult.IsError);
        Assert.Contains("timed out", toolResult.Content);
    }
}
