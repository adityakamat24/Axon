using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the per-turn dynamic-context seam (<c>ReasoningOrchestratorOptions.TurnContextProvider</c>) — the
/// channel that tells the model what's on the user's screen (board deixis) / what happened while they were away,
/// WITHOUT invalidating the prompt cache. Asserts: a non-null provider appends EXACTLY one extra system block
/// AFTER the breakpoint block (the cached tools+system prefix is untouched — the breakpoint stays on the second
/// block and the volatile block carries none); a null/empty provider leaves requests byte-identical to before
/// (two blocks); the provider is snapshotted ONCE per turn so every round of a multi-round turn sends the same
/// context even if the underlying state changes mid-turn; and a throwing provider is swallowed. Fully offline.
/// </summary>
public sealed class TurnContextSeamTests
{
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

    private static (Fakes.FakeLlmClient llm, ReasoningOrchestrator orch, AxonDatabase db, string dir) Build(
        Func<string?>? provider, params Fakes.ScriptedResponse[] script)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-ctx-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKey();
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        registry.Register(new NoopTool());

        var llm = new Fakes.FakeLlmClient(script);

        var orch = new ReasoningOrchestrator(
            llm, registry, new ConversationStore(), new StubReader(),
            new SqliteAuditLog(db, key), new YesGate(), new CapabilityEnforcer(),
            new SpendLimiter(db, key, 5m), new TrustPin(),
            new ReasoningOrchestratorOptions("claude-haiku-4-5", 512, "You are Axon.", 0.01m,
                TurnContextProvider: provider));
        return (llm, orch, db, dir);
    }

    private static void CleanUp(AxonDatabase db, string dir)
    {
        db.Dispose();
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Provider_AppendsThirdBlock_AfterTheBreakpoint_CacheSafe()
    {
        var (llm, orch, db, dir) = Build(() => "[On the user's screen: a news board]",
            Fakes.FakeLlmClient.Text("hi"));
        try
        {
            await orch.RunAsync("what's on screen?", null, default);

            var sys = llm.ReceivedRequests.Single().System;
            Assert.Equal(3, sys.Count);
            Assert.False(sys[0].CacheBreakpoint);
            Assert.True(sys[1].CacheBreakpoint);                       // the breakpoint did NOT move
            Assert.False(sys[2].CacheBreakpoint);                      // the volatile block is uncached
            Assert.Equal("[On the user's screen: a news board]", sys[2].Text);
        }
        finally { CleanUp(db, dir); }
    }

    [Fact]
    public async Task NullOrEmptyProvider_LeavesRequestsUnchanged()
    {
        foreach (Func<string?>? provider in new Func<string?>?[] { null, () => null, () => "  " })
        {
            var (llm, orch, db, dir) = Build(provider, Fakes.FakeLlmClient.Text("hi"));
            try
            {
                await orch.RunAsync("hello", null, default);

                var sys = llm.ReceivedRequests.Single().System;
                Assert.Equal(2, sys.Count);                            // byte-identical to the pre-seam shape
                Assert.True(sys[1].CacheBreakpoint);
            }
            finally { CleanUp(db, dir); }
        }
    }

    [Fact]
    public async Task Provider_IsSnapshottedOnce_ConstantAcrossRounds()
    {
        int calls = 0;
        var (llm, orch, db, dir) = Build(
            () => $"[context v{++calls}]", // mutates per call — a per-round call would churn the request
            Fakes.FakeLlmClient.ToolUse("tu_1", "noop", "{}"),
            Fakes.FakeLlmClient.ToolUse("tu_2", "noop", "{}"),
            Fakes.FakeLlmClient.Text("done"));
        try
        {
            await orch.RunAsync("multi-round", null, default);

            Assert.Equal(1, calls);                                    // snapshotted once per turn
            Assert.Equal(3, llm.ReceivedRequests.Count);
            Assert.All(llm.ReceivedRequests, r =>
                Assert.Equal("[context v1]", r.System[2].Text));       // identical block every round
        }
        finally { CleanUp(db, dir); }
    }

    [Fact]
    public async Task ThrowingProvider_IsSwallowed_TurnProceedsWithoutContext()
    {
        var (llm, orch, db, dir) = Build(
            () => throw new InvalidOperationException("boom"),
            Fakes.FakeLlmClient.Text("hi"));
        try
        {
            string reply = await orch.RunAsync("hello", null, default);

            Assert.Equal("hi", reply);
            Assert.Equal(2, llm.ReceivedRequests.Single().System.Count); // no context block, no crash
        }
        finally { CleanUp(db, dir); }
    }
}
