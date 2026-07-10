using System.Collections.Generic;
using System.Runtime.Versioning;
using Axon.Actions;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// END-TO-END SAFETY PROOF for the tier-5 VISION ACT tools (AXON_PRD.md §8 tier 5 / §12). This is the key
/// guarantee of the milestone: a click/type is GATED — it goes ground → show target → confirm → inject, and a
/// DENY injects nothing. The whole real stack is driven offline:
///
/// <list type="bullet">
///   <item>the REAL <see cref="ReasoningOrchestrator"/> + a scripted <see cref="Axon.Tests.Fakes.FakeLlmClient"/>;</item>
///   <item>the REAL safety substrate — <see cref="SqliteAuditLog"/> on a temp <see cref="AxonDatabase"/> with a
///   fixed-key fake <see cref="IAppKeyProvider"/>, the real <see cref="CapabilityEnforcer"/>, real
///   <see cref="TrustPin"/>, real <see cref="SpendLimiter"/>, a real <see cref="ConfirmationGate"/>, and a
///   <see cref="ToolRegistry"/> opened by <see cref="SafetyReadiness"/>(true);</item>
///   <item>a FAKE <see cref="IVisionGroundingClient"/> that returns a fixed monitor-relative point;</item>
///   <item>a RECORDING <see cref="IInputInjector"/> that records every call and moves NOTHING;</item>
///   <item>a stub capture returning one dummy <see cref="ScreenshotResult"/> (no live desktop).</item>
/// </list>
///
/// <para>Scenarios: (1) the gate APPROVES a <c>click_element</c> → the recorder got exactly ONE click at the
/// grounded point (monitor-relative point + the monitor's virtual-desktop origin), the show-target callback
/// fired with that point, the audit log recorded dispatch+ok, and the chain verifies; (2) the gate DENIES →
/// ZERO clicks and the tool_result is the declined error; (3) <c>type_text</c> denied → ZERO TypeText calls.
/// Together these prove on-screen clicking/typing cannot happen without confirmation.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VisionActionLoopTests
{
    private const string Model = "claude-haiku-4-5";

    private static ReasoningOrchestratorOptions Options() =>
        new(Model, MaxTokens: 512, SystemPrompt: "You are Axon.", EstimatedUsdPerCall: 0.01m);

    /// <summary>Deterministic 32-byte HMAC key — reproducible, DPAPI-independent (mirrors the other tests).</summary>
    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key;
        public FixedKeyProvider()
        {
            _key = new byte[32];
            for (int i = 0; i < _key.Length; i++) _key[i] = (byte)(0x42 + i);
        }
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    private sealed class PermissiveReadiness : ISafetyReadiness
    {
        public bool DangerousToolsEnabled => true;
        public string? BlockReason => null;
    }

    /// <summary>Action results are trusted status strings, so the reader is never invoked; identity is enough.</summary>
    private sealed class StubReader : IUntrustedReader
    {
        public Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default) =>
            Task.FromResult(rawBody);
    }

    /// <summary>A grounding client that always locates the element at a fixed MONITOR-RELATIVE point.</summary>
    private sealed class FakeGrounding : IVisionGroundingClient
    {
        private readonly PhysicalPoint? _point;
        public FakeGrounding(PhysicalPoint? point) => _point = point;
        public string? LastDescription { get; private set; }
        public Task<PhysicalPoint?> LocateAsync(
            ScreenshotResult resizedShot, string description, int monitorWidth, int monitorHeight, CancellationToken ct = default)
        {
            LastDescription = description;
            return Task.FromResult(_point);
        }
    }

    /// <summary>An injector that records every call and performs NO real input (the suite never moves the mouse).</summary>
    private sealed class RecordingInjector : IInputInjector
    {
        public List<(int X, int Y)> Clicks { get; } = new();
        public List<(int X, int Y)> Moves { get; } = new();
        public List<string> Typed { get; } = new();
        public List<string> Keys { get; } = new();
        public List<(string Dir, int Amount)> Scrolls { get; } = new();

        public void MoveTo(int physX, int physY) => Moves.Add((physX, physY));
        public void Click(int physX, int physY) => Clicks.Add((physX, physY));
        public void TypeText(string text) => Typed.Add(text);
        public void PressKey(string keys) => Keys.Add(keys);
        public void Scroll(string direction, int amount) => Scrolls.Add((direction, amount));
    }

    /// <summary>One stubbed monitor at a non-zero virtual-desktop origin, so the relative→absolute offset is provable.</summary>
    private static IReadOnlyList<ScreenshotResult> FakeCapture() => new[]
    {
        new ScreenshotResult(
            JpegBytes: new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 },
            Base64: "/9j/2Q==",
            Label: "Display 'FAKE' (primary display with cursor)",
            Bounds: new PixelRect(X: 100, Y: 50, Width: 1920, Height: 1080)),
    };

    private static IReadOnlyList<TurnBlock> BlocksOfLastUserTurn(ConversationStore store) =>
        store.Privileged.Last(t => t.Role == "user").Blocks;

    // ── (1) APPROVE: click_element clicks exactly the grounded point, audits dispatch+ok, chain verifies ──

    [Fact]
    public async Task ClickElement_Approved_InjectsOneClickAtGroundedPoint_AndAudits()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-vision-act-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        try
        {
            var key = new FixedKeyProvider();
            var audit = new SqliteAuditLog(db, key);
            var store = new ConversationStore();

            // Grounding finds the element at monitor-relative (300, 200); the active monitor's origin is
            // (100, 50), so the ABSOLUTE virtual-desktop click point must be (400, 250).
            var grounding = new FakeGrounding(new PhysicalPoint(300, 200));
            var injector = new RecordingInjector();

            var shownTargets = new List<(int X, int Y, string Label)>();
            Action<int, int, string> showTarget = (x, y, label) => shownTargets.Add((x, y, label));

            var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
            foreach (ITool t in VisionActionToolFactory.CreateAll(FakeCapture, grounding, injector, showTarget))
                registry.Register(t);

            // The real ConfirmationGate, wired to APPROVE; record that it was actually consulted.
            bool gateRaised = false;
            var gate = new ConfirmationGate();
            gate.ConfirmationNeeded += (_, tcs) => { gateRaised = true; tcs.TrySetResult(true); };

            var llm = new Fakes.FakeLlmClient(
                Fakes.FakeLlmClient.ToolUse("tu_click", "click_element", """{"description":"the Save button"}"""),
                Fakes.FakeLlmClient.Text("Clicked the Save button."));

            var orchestrator = new ReasoningOrchestrator(
                llm, registry, store, new StubReader(), audit, gate,
                new CapabilityEnforcer(), new SpendLimiter(db, key, dailyCapUsd: 5m), new TrustPin(), Options());

            long auditBefore = await audit.CountAsync();
            string final = await orchestrator.RunAsync("click the save button", null, default);

            Assert.Equal("Clicked the Save button.", final);

            // The real gate was consulted, and the target was shown BEFORE the click (during the confirm step).
            Assert.True(gateRaised, "the real ConfirmationGate must have asked before clicking");
            Assert.Single(shownTargets);
            Assert.Equal((400, 250, "the Save button"), shownTargets[0]);

            // EXACTLY ONE click, at the grounded ABSOLUTE point (relative + monitor origin); nothing else injected.
            Assert.Single(injector.Clicks);
            Assert.Equal((400, 250), injector.Clicks[0]);
            Assert.Empty(injector.Typed);
            Assert.Empty(injector.Keys);
            Assert.Empty(injector.Scrolls);

            // The grounding client saw the model's description verbatim.
            Assert.Equal("the Save button", grounding.LastDescription);

            // The tool_result is a success.
            var result = BlocksOfLastUserTurn(store).OfType<TurnToolResult>().Single();
            Assert.Equal("tu_click", result.ToolUseId);
            Assert.False(result.IsError);

            // Audit recorded the W5 "confirm.granted" decision row, then dispatch + ok bracketing execute
            // (three appends total), and the chain verifies clean.
            Assert.Equal(auditBefore + 3, await audit.CountAsync());
            Assert.True(await audit.VerifyChainAsync(), "audit chain must verify after the approved click");

            var rows = db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT action, result FROM audit ORDER BY seq ASC;";
                using var rdr = cmd.ExecuteReader();
                var list = new List<(string Action, string Result)>();
                while (rdr.Read()) list.Add((rdr.GetString(0), rdr.GetString(1)));
                return list;
            });
            Assert.Contains(("click_element", "dispatched"), rows);
            Assert.Contains(("click_element", "ok"), rows);
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    // ── (2) DENY: click_element injects NOTHING; tool_result is the declined error ───────────────────────

    [Fact]
    public async Task ClickElement_Denied_InjectsNothing_ResultIsDeclined()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-vision-act-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        try
        {
            var key = new FixedKeyProvider();
            var audit = new SqliteAuditLog(db, key);
            var store = new ConversationStore();

            // Grounding WOULD find a point — proving the gate, not grounding, is what stops the click.
            var grounding = new FakeGrounding(new PhysicalPoint(300, 200));
            var injector = new RecordingInjector();

            var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
            foreach (ITool t in VisionActionToolFactory.CreateAll(FakeCapture, grounding, injector, null))
                registry.Register(t);

            var gate = new ConfirmationGate();
            gate.ConfirmationNeeded += (_, tcs) => tcs.TrySetResult(false); // DENY

            var llm = new Fakes.FakeLlmClient(
                Fakes.FakeLlmClient.ToolUse("tu_click", "click_element", """{"description":"the Save button"}"""),
                Fakes.FakeLlmClient.Text("Okay, I won't click."));

            var orchestrator = new ReasoningOrchestrator(
                llm, registry, store, new StubReader(), audit, gate,
                new CapabilityEnforcer(), new SpendLimiter(db, key, dailyCapUsd: 5m), new TrustPin(), Options());

            string final = await orchestrator.RunAsync("click the save button", null, default);
            Assert.Equal("Okay, I won't click.", final);

            // NOTHING was injected — the deny short-circuited before ExecuteAsync.
            Assert.Empty(injector.Clicks);
            Assert.Empty(injector.Moves);
            Assert.Empty(injector.Typed);
            Assert.Empty(injector.Keys);
            Assert.Empty(injector.Scrolls);

            // The tool_result is the declined error.
            var result = BlocksOfLastUserTurn(store).OfType<TurnToolResult>().Single();
            Assert.Equal("tu_click", result.ToolUseId);
            Assert.True(result.IsError);
            Assert.Equal("user declined", result.Content);
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    // ── (3) DENY: type_text injects no keystrokes ────────────────────────────────────────────────────────

    [Fact]
    public async Task TypeText_Denied_InjectsNoKeystrokes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-vision-act-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        try
        {
            var key = new FixedKeyProvider();
            var audit = new SqliteAuditLog(db, key);
            var store = new ConversationStore();
            var injector = new RecordingInjector();

            var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
            foreach (ITool t in VisionActionToolFactory.CreateAll(
                         FakeCapture, new FakeGrounding(new PhysicalPoint(1, 1)), injector, null))
                registry.Register(t);

            var gate = new ConfirmationGate();
            gate.ConfirmationNeeded += (_, tcs) => tcs.TrySetResult(false); // DENY

            var llm = new Fakes.FakeLlmClient(
                Fakes.FakeLlmClient.ToolUse("tu_type", "type_text", """{"text":"hello world"}"""),
                Fakes.FakeLlmClient.Text("Okay, I won't type that."));

            var orchestrator = new ReasoningOrchestrator(
                llm, registry, store, new StubReader(), audit, gate,
                new CapabilityEnforcer(), new SpendLimiter(db, key, dailyCapUsd: 5m), new TrustPin(), Options());

            string final = await orchestrator.RunAsync("type hello world", null, default);
            Assert.Equal("Okay, I won't type that.", final);

            // No keystrokes were injected.
            Assert.Empty(injector.Typed);

            var result = BlocksOfLastUserTurn(store).OfType<TurnToolResult>().Single();
            Assert.Equal("tu_type", result.ToolUseId);
            Assert.True(result.IsError);
            Assert.Equal("user declined", result.Content);
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    // ── (4) APPROVE then NOT-FOUND: grounding fails ⇒ confirm still runs but NO click is injected ────────

    [Fact]
    public async Task ClickElement_Approved_ButNotLocated_InjectsNothing_ResultIsError()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-vision-act-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        try
        {
            var key = new FixedKeyProvider();
            var audit = new SqliteAuditLog(db, key);
            var store = new ConversationStore();

            var grounding = new FakeGrounding(point: null); // element NOT found
            var injector = new RecordingInjector();
            var shownTargets = new List<(int X, int Y, string Label)>();

            var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
            foreach (ITool t in VisionActionToolFactory.CreateAll(
                         FakeCapture, grounding, injector, (x, y, l) => shownTargets.Add((x, y, l))))
                registry.Register(t);

            // Even though the human APPROVES, a not-found must never click.
            var gate = new ConfirmationGate();
            gate.ConfirmationNeeded += (_, tcs) => tcs.TrySetResult(true);

            var llm = new Fakes.FakeLlmClient(
                Fakes.FakeLlmClient.ToolUse("tu_click", "click_element", """{"description":"a button that isn't there"}"""),
                Fakes.FakeLlmClient.Text("I couldn't find that on screen."));

            var orchestrator = new ReasoningOrchestrator(
                llm, registry, store, new StubReader(), audit, gate,
                new CapabilityEnforcer(), new SpendLimiter(db, key, dailyCapUsd: 5m), new TrustPin(), Options());

            string final = await orchestrator.RunAsync("click the nonexistent button", null, default);
            Assert.Equal("I couldn't find that on screen.", final);

            // No target was shown (nothing to point at) and NOTHING was injected.
            Assert.Empty(shownTargets);
            Assert.Empty(injector.Clicks);
            Assert.Empty(injector.Moves);

            var result = BlocksOfLastUserTurn(store).OfType<TurnToolResult>().Single();
            Assert.Equal("tu_click", result.ToolUseId);
            Assert.True(result.IsError);
            Assert.Contains("couldn't locate", result.Content);
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }
}
