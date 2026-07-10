using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers WORKSTREAM W6's adaptive round budget: a turn that spends EVERY round on pure reads (descriptor
/// tier <see cref="ToolTier.ReadOnlyPerception"/>/<see cref="ToolTier.AppApi"/>, never confirmation-gated,
/// dangerous, or state-mutating) earns a one-time +<see cref="ReasoningOrchestrator.AdaptiveBonusRounds"/>
/// bonus instead of being cut off mid-gather at <see cref="ReasoningOrchestrator.MaxRounds"/> — but a turn
/// that runs even ONE tool outside that safe set never gets the extension, regardless of when it ran.
/// Fully offline (scripted <see cref="Fakes.FakeLlmClient"/> + the real §12 safety substrate on a temp DB).
/// </summary>
public sealed class AdaptiveRoundBudgetTests
{
    private const string Model = "claude-haiku-4-5";
    private static readonly JsonElement ObjSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement;

    // ── IsReadOnlyDescriptor: the pure gate-matrix predicate ────────────────────────

    private static ToolDescriptor Desc(
        ToolTier tier,
        bool requiresConfirmation = false,
        bool spendsMoney = false,
        bool fsWrite = false,
        bool mutatesState = false) =>
        new("t", "t tool.", ObjSchema, tier,
            new CapabilityScope(
                RequiresConfirmation: requiresConfirmation,
                SpendsMoney: spendsMoney,
                FsRead: Array.Empty<string>(),
                FsWrite: fsWrite ? new[] { "C:\\x" } : Array.Empty<string>(),
                NetHosts: Array.Empty<string>(),
                TouchesUntrustedContent: false,
                MutatesState: mutatesState));

    [Theory]
    [InlineData(ToolTier.ReadOnlyPerception, true)]
    [InlineData(ToolTier.AppApi, true)]
    [InlineData(ToolTier.KnownSkill, false)]
    [InlineData(ToolTier.SystemCall, false)]
    [InlineData(ToolTier.Uia, false)]
    [InlineData(ToolTier.Vision, false)]
    public void IsReadOnlyDescriptor_TierMatrix(ToolTier tier, bool expectedReadOnly)
    {
        Assert.Equal(expectedReadOnly, ReasoningOrchestrator.IsReadOnlyDescriptor(Desc(tier)));
    }

    [Fact]
    public void IsReadOnlyDescriptor_False_WhenRequiresConfirmation()
    {
        Assert.False(ReasoningOrchestrator.IsReadOnlyDescriptor(
            Desc(ToolTier.ReadOnlyPerception, requiresConfirmation: true)));
    }

    [Fact]
    public void IsReadOnlyDescriptor_False_WhenSpendsMoney()
    {
        Assert.False(ReasoningOrchestrator.IsReadOnlyDescriptor(
            Desc(ToolTier.AppApi, spendsMoney: true)));
    }

    [Fact]
    public void IsReadOnlyDescriptor_False_WhenWritesFiles()
    {
        Assert.False(ReasoningOrchestrator.IsReadOnlyDescriptor(
            Desc(ToolTier.ReadOnlyPerception, fsWrite: true)));
    }

    [Fact]
    public void IsReadOnlyDescriptor_False_WhenMutatesState()
    {
        Assert.False(ReasoningOrchestrator.IsReadOnlyDescriptor(
            Desc(ToolTier.ReadOnlyPerception, mutatesState: true)));
    }

    // ── End-to-end: RunAsync actually extends / never extends ──────────────────────

    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        public byte[] GetAuditHmacKey()
        {
            var k = new byte[32];
            for (int i = 0; i < k.Length; i++) k[i] = (byte)(0x11 + i);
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

    /// <summary>A trivial always-succeeds READ-ONLY tool (ReadOnlyPerception, no confirm/danger/mutate).</summary>
    private sealed class ReadOnlyTool : ITool
    {
        public ReadOnlyTool(string name = "read_thing") =>
            Descriptor = new(name, $"{name} tool.", ObjSchema, ToolTier.ReadOnlyPerception, CapabilityScope.ReadOnly());
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default) =>
            Task.FromResult(ToolResult.Ok(id, "ok"));
    }

    /// <summary>A trivial always-succeeds tool OUTSIDE the safe read-only set (SystemCall tier).</summary>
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

    private static Harness NewHarness(ILlmClient llm, params ITool[] tools)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-adaptround-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKeyProvider();
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        foreach (var t in tools) registry.Register(t);
        var store = new ConversationStore();

        var orchestrator = new ReasoningOrchestrator(
            llm, registry, store, new StubReader(),
            new SqliteAuditLog(db, key), new YesGate(), new CapabilityEnforcer(),
            new SpendLimiter(db, key, dailyCapUsd: 5m), new TrustPin(),
            new ReasoningOrchestratorOptions(Model, 512, "You are Axon.", 0.01m));

        return new Harness { Orchestrator = orchestrator, Store = store, Db = db, Dir = dir };
    }

    /// <summary>Scripts <paramref name="rounds"/> tool_use rounds against <paramref name="toolName"/>.</summary>
    private static List<Fakes.ScriptedResponse> RoundsOf(int rounds, string toolName)
    {
        var responses = new List<Fakes.ScriptedResponse>(rounds);
        for (int i = 0; i < rounds; i++)
            responses.Add(Fakes.FakeLlmClient.ToolUse($"tu_{i}", toolName, "{}"));
        return responses;
    }

    [Fact]
    public async Task AllReadOnlyRounds_ExtendsPastMaxRounds_UpToAdaptiveMaxRounds()
    {
        // MaxRounds (12) read-only tool rounds, THEN ONE more read-only round (round 13 — only reachable if the
        // budget actually extended), THEN a normal end_turn reply. If the extension did NOT happen, the loop
        // would stop at round 12 and issue the tools-off cap-hit summary call instead of this 14th scripted
        // response (which is a plain end_turn text with tools still nominally available).
        var responses = RoundsOf(ReasoningOrchestrator.MaxRounds + 1, "read_thing");
        responses.Add(Fakes.FakeLlmClient.Text("Here's everything I found."));
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm, new ReadOnlyTool());

        string reply = await h.Orchestrator.RunAsync("gather everything read-only", null, default);

        Assert.Equal("Here's everything I found.", reply);
        // MaxRounds+1 tool rounds + the final text round — no cap-hit summary call was needed.
        Assert.Equal(ReasoningOrchestrator.MaxRounds + 2, llm.ReceivedRequests.Count);
        // The 13th request (index MaxRounds) is a NORMAL round — tools still on, not the constrained summary call.
        var extendedRoundRequest = llm.ReceivedRequests[ReasoningOrchestrator.MaxRounds];
        Assert.Equal(ToolChoiceMode.Auto, extendedRoundRequest.ToolChoice.Mode);
    }

    [Fact]
    public async Task AllReadOnlyRounds_StillCappedAtAdaptiveMaxRounds()
    {
        // Script AdaptiveMaxRounds (18) read-only rounds and nothing else: the loop must stop there (never run a
        // 19th round) and fall to the cap-hit summary call — exactly ONE extra request beyond AdaptiveMaxRounds.
        var responses = RoundsOf(ReasoningOrchestrator.AdaptiveMaxRounds, "read_thing");
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm, new ReadOnlyTool());

        string reply = await h.Orchestrator.RunAsync("gather forever", null, default);

        Assert.Contains("ran out of steps", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ReasoningOrchestrator.AdaptiveMaxRounds + 1, llm.ReceivedRequests.Count);
    }

    [Fact]
    public async Task MutatingToolAnyRound_NeverExtends_CapsAtMaxRounds()
    {
        // Every round runs the SystemCall-tier tool (not read-only) for MaxRounds rounds — the adaptive
        // extension must never trigger, so the loop hits the honest cap-hit summary call at exactly MaxRounds.
        var responses = RoundsOf(ReasoningOrchestrator.MaxRounds, "mutate_thing");
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm, new MutatingTool());

        string reply = await h.Orchestrator.RunAsync("do a mutating chain", null, default);

        Assert.Contains("ran out of steps", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ReasoningOrchestrator.MaxRounds + 1, llm.ReceivedRequests.Count);
    }

    [Fact]
    public async Task OneMutatingRoundAmongReadOnlyRounds_LatchesFalse_NeverExtends()
    {
        // Read-only, read-only, ..., ONE mutating round in the middle, then read-only again up to MaxRounds.
        // A single non-read-only round anywhere in the turn must permanently disqualify the extension.
        var responses = new List<Fakes.ScriptedResponse>();
        for (int i = 0; i < ReasoningOrchestrator.MaxRounds; i++)
            responses.Add(i == 3
                ? Fakes.FakeLlmClient.ToolUse($"tu_{i}", "mutate_thing", "{}")
                : Fakes.FakeLlmClient.ToolUse($"tu_{i}", "read_thing", "{}"));
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm, new ReadOnlyTool(), new MutatingTool());

        string reply = await h.Orchestrator.RunAsync("mostly reads, one mutation", null, default);

        Assert.Contains("ran out of steps", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ReasoningOrchestrator.MaxRounds + 1, llm.ReceivedRequests.Count);
    }

    [Fact]
    public async Task UnknownTool_TreatedAsNotReadOnly_NeverExtends()
    {
        // The model asks for a tool that isn't registered every round. An unresolvable name must be treated
        // conservatively (NOT read-only) so a hallucinated tool chain never earns the adaptive bonus.
        var responses = RoundsOf(ReasoningOrchestrator.MaxRounds, "no_such_tool");
        var llm = new Fakes.FakeLlmClient(responses);

        using var h = NewHarness(llm); // no tools registered at all

        string reply = await h.Orchestrator.RunAsync("call a tool that doesn't exist", null, default);

        Assert.Contains("ran out of steps", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ReasoningOrchestrator.MaxRounds + 1, llm.ReceivedRequests.Count);
    }
}
