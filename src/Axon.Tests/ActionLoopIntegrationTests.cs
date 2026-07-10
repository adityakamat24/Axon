using System.Text.Json;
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
/// END-TO-END integration of a tier-3 ACTION through the REAL <see cref="ReasoningOrchestrator"/> gate
/// pipeline (AXON_PRD.md §8/§12). Unlike <see cref="ActionToolTests"/> (which exercises the tool in
/// isolation) and <see cref="ToolLoopTests"/> (which uses fake tools), this test drives the WHOLE stack:
///
/// <list type="bullet">
///   <item>a scripted <see cref="Axon.Tests.Fakes.FakeLlmClient"/> for the model side (no network);</item>
///   <item>the REAL safety substrate — <see cref="SqliteAuditLog"/> on a temp <see cref="AxonDatabase"/>
///   with a fixed-key fake <see cref="IAppKeyProvider"/>, the real <see cref="CapabilityEnforcer"/>, real
///   <see cref="TrustPin"/>, real <see cref="SpendLimiter"/>, a real <see cref="ConfirmationGate"/>, and a
///   <see cref="ToolRegistry"/> opened by <see cref="SafetyReadiness"/>(true);</item>
///   <item>a REAL <see cref="SystemActions"/>-backed file action tool, scope-confined to a TEMP directory.</item>
/// </list>
///
/// <para>It proves the chain that matters for a dangerous action: gate → confirm → audit → execute, plus
/// scope confinement, all through the real loop. Three scenarios: (1) the confirmation gate APPROVES — the
/// file is actually written/deleted, two audit records (dispatch + outcome) bracket the execute, and the
/// hash chain still verifies clean; (2) the gate DENIES — the side effect does NOT happen and the
/// tool_result is the declined error; (3) a path OUTSIDE the temp scope — a scope-violation tool_result and
/// no side effect.</para>
///
/// <para><b>Safety discipline.</b> Every filesystem operation here is confined to a freshly-created TEMP
/// directory that is deleted on dispose; no real user file or repo file is ever touched. The delete test
/// sends a temp file to the Recycle Bin (recoverable) and only asserts the original path is gone — it never
/// inspects or empties the Recycle Bin.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ActionLoopIntegrationTests
{
    private const string Model = "claude-haiku-4-5";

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

    /// <summary>
    /// A real action tool wrapped so its declared <see cref="CapabilityScope"/> is confined to a TEMP root
    /// instead of the user profile. Execution still flows through the REAL <see cref="SystemActions"/>
    /// (real File I/O / Recycle Bin), so the only thing narrowed is the enforcer's confinement boundary —
    /// exactly the pattern <see cref="ActionToolTests"/> uses to make an out-of-root target provable.
    /// </summary>
    private sealed class TempScopedTool : ITool
    {
        private readonly ITool _inner;
        public TempScopedTool(ITool inner, string tempRoot, bool requiresConfirmation)
        {
            _inner = inner;
            Descriptor = inner.Descriptor with
            {
                Scope = new CapabilityScope(
                    RequiresConfirmation: requiresConfirmation,
                    SpendsMoney: false,
                    FsRead: new[] { tempRoot },
                    FsWrite: new[] { tempRoot },
                    NetHosts: Array.Empty<string>(),
                    TouchesUntrustedContent: false),
            };
        }

        public ToolDescriptor Descriptor { get; }

        public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default) =>
            _inner.ExecuteAsync(toolUseId, input, ct);
    }

    /// <summary>The full real-stack harness over a temp DB + temp file root; disposes both on Dispose.</summary>
    private sealed class Harness : IDisposable
    {
        public required ReasoningOrchestrator Orchestrator { get; init; }
        public required ConversationStore Store { get; init; }
        public required SqliteAuditLog Audit { get; init; }
        public required ConfirmationGate Gate { get; init; }
        public required AxonDatabase Db { get; init; }
        public required string Dir { get; init; }
        public required string TempRoot { get; init; }

        /// <summary>Set true the first time the real <see cref="ConfirmationGate"/> raised its event.</summary>
        public bool GateRaised { get; set; }

        public void Dispose()
        {
            Db.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true); }
            catch (IOException) { }
        }
    }

    /// <summary>A tool-less reader; action results are trusted status strings, so it is never invoked.</summary>
    private sealed class StubReader : IUntrustedReader
    {
        public Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default) =>
            Task.FromResult(rawBody);
    }

    private static IReadOnlyList<TurnBlock> BlocksOfLastUserTurn(ConversationStore store) =>
        store.Privileged.Last(t => t.Role == "user").Blocks;

    private static string JsonArg(object obj) => JsonSerializer.Serialize(obj);

    // ── (1) APPROVE: write_file actually writes, audit brackets the execute, chain verifies ──────────

    [Fact]
    public async Task WriteFile_Approved_ActuallyWrites_AuditsDispatchAndResult_ChainVerifies()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-action-loop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string tempRoot = Path.Combine(dir, "scope");
        Directory.CreateDirectory(tempRoot);
        string targetPath = Path.Combine(tempRoot, "notes.txt");

        using var h = BuildAt(dir, tempRoot,
            new Fakes.FakeLlmClient(
                Fakes.FakeLlmClient.ToolUse("tu_1", "write_file",
                    JsonArg(new { path = targetPath, content = "hello from the loop" })),
                Fakes.FakeLlmClient.Text("Done — I created the file.")),
            new WriteFileTool(new SystemActions(), new[] { tempRoot }),
            requiresConfirmation: true,
            approve: true); // APPROVE

        long auditBefore = await h.Audit.CountAsync();
        string final = await h.Orchestrator.RunAsync("make a notes file", null, default);

        // The file was actually written by the real SystemActions through the loop.
        Assert.True(File.Exists(targetPath));
        Assert.Equal("hello from the loop", File.ReadAllText(targetPath));

        // The loop completed with the model's end_turn text.
        Assert.Equal("Done — I created the file.", final);

        // The confirmation gate was actually consulted (a real ConfirmationGate raised the event).
        Assert.True(h.GateRaised, "the real ConfirmationGate must have asked for confirmation");

        // The tool_result for the write is a success (not an error).
        var result = BlocksOfLastUserTurn(h.Store).OfType<TurnToolResult>().Single();
        Assert.Equal("tu_1", result.ToolUseId);
        Assert.False(result.IsError);

        // Three audit records: the W5 "confirm.granted" decision row, then "dispatched" and the outcome ("ok")
        // bracketing the execute.
        Assert.Equal(auditBefore + 3, await h.Audit.CountAsync());

        // The hash chain still verifies clean after recording the dispatch + result.
        Assert.True(await h.Audit.VerifyChainAsync(), "audit chain must verify after the approved action");
    }

    // ── (1b) APPROVE: delete_file actually sends the file to the Recycle Bin ─────────────────────────

    [Fact]
    public async Task DeleteFile_Approved_ActuallyDeletes_AuditsAndChainVerifies()
    {
        // Pre-seed a file inside what WILL be the harness temp root via a two-phase build.
        string dir = Path.Combine(Path.GetTempPath(), "axon-action-loop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string tempRoot = Path.Combine(dir, "scope");
        Directory.CreateDirectory(tempRoot);
        string victim = Path.Combine(tempRoot, "delete-me.txt");
        File.WriteAllText(victim, "deletable");
        Assert.True(File.Exists(victim));

        using var h = BuildAt(dir, tempRoot,
            new Fakes.FakeLlmClient(
                Fakes.FakeLlmClient.ToolUse("tu_del", "delete_file", JsonArg(new { path = victim })),
                Fakes.FakeLlmClient.Text("Deleted it (it's in the Recycle Bin).")),
            new DeleteFileTool(new SystemActions(), new[] { tempRoot }),
            requiresConfirmation: true,
            approve: true);

        long auditBefore = await h.Audit.CountAsync();
        string final = await h.Orchestrator.RunAsync("delete that file", null, default);

        // The original is gone (sent to the Recycle Bin — recoverable). We do NOT inspect the Recycle Bin.
        Assert.False(File.Exists(victim));
        Assert.Equal("Deleted it (it's in the Recycle Bin).", final);

        var result = BlocksOfLastUserTurn(h.Store).OfType<TurnToolResult>().Single();
        Assert.False(result.IsError);

        // Three audit records: the W5 "confirm.granted" decision row, then "dispatched" and "ok".
        Assert.Equal(auditBefore + 3, await h.Audit.CountAsync());
        Assert.True(await h.Audit.VerifyChainAsync());
    }

    // ── (2) DENY: write_file does NOT write; tool_result is the declined error ───────────────────────

    [Fact]
    public async Task WriteFile_Denied_FileUnchanged_ResultIsDeclined()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-action-loop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string tempRoot = Path.Combine(dir, "scope");
        Directory.CreateDirectory(tempRoot);
        string targetPath = Path.Combine(tempRoot, "should-not-exist.txt");

        using var h = BuildAt(dir, tempRoot,
            new Fakes.FakeLlmClient(
                Fakes.FakeLlmClient.ToolUse("tu_1", "write_file",
                    JsonArg(new { path = targetPath, content = "must not be written" })),
                Fakes.FakeLlmClient.Text("Okay, I won't create it.")),
            new WriteFileTool(new SystemActions(), new[] { tempRoot }),
            requiresConfirmation: true,
            approve: false); // DENY

        string final = await h.Orchestrator.RunAsync("make a file but I'll say no", null, default);

        // The side effect did NOT happen.
        Assert.False(File.Exists(targetPath));
        Assert.Equal("Okay, I won't create it.", final);

        // The tool_result is the declined error.
        var result = BlocksOfLastUserTurn(h.Store).OfType<TurnToolResult>().Single();
        Assert.Equal("tu_1", result.ToolUseId);
        Assert.True(result.IsError);
        Assert.Equal("user declined", result.Content);
    }

    // ── (3) SCOPE: a write OUTSIDE the temp root is a scope violation; no side effect ────────────────

    [Fact]
    public async Task WriteFile_OutsideScope_IsScopeViolation_NoSideEffect_EvenIfApproved()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-action-loop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string tempRoot = Path.Combine(dir, "scope");
        Directory.CreateDirectory(tempRoot);

        // A sibling temp dir OUTSIDE the granted scope root (prefix-confusion-safe, never inside tempRoot).
        string outsideDir = Path.Combine(Path.GetTempPath(), "axon-OUTSIDE-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        string outsidePath = Path.Combine(outsideDir, "escape.txt");

        try
        {
            using var h = BuildAt(dir, tempRoot,
                new Fakes.FakeLlmClient(
                    Fakes.FakeLlmClient.ToolUse("tu_1", "write_file",
                        JsonArg(new { path = outsidePath, content = "escape attempt" })),
                    Fakes.FakeLlmClient.Text("I can't write outside your allowed folder.")),
                new WriteFileTool(new SystemActions(), new[] { tempRoot }),
                requiresConfirmation: true,
                approve: true); // even APPROVED, the scope gate fires FIRST and the tool never runs

            string final = await h.Orchestrator.RunAsync("write outside the sandbox", null, default);

            // The out-of-scope file was NEVER created.
            Assert.False(File.Exists(outsidePath));
            Assert.Equal("I can't write outside your allowed folder.", final);

            // The tool_result is a scope-violation error.
            var result = BlocksOfLastUserTurn(h.Store).OfType<TurnToolResult>().Single();
            Assert.Equal("tu_1", result.ToolUseId);
            Assert.True(result.IsError);
            Assert.Contains("outside the declared", result.Content);
        }
        finally
        {
            try { Directory.Delete(outsideDir, recursive: true); } catch { /* best effort */ }
        }
    }

    // ── build helpers ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds a harness rooted at a CALLER-supplied temp dir (so a victim file can be pre-seeded inside the
    /// scope root before the loop runs). Mirrors <see cref="NewHarness"/> but takes the directories as input.
    /// </summary>
    private static Harness BuildAt(
        string dir, string tempRoot, Axon.Tests.Fakes.FakeLlmClient llm, ITool realInnerTool,
        bool requiresConfirmation, bool approve)
    {
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKeyProvider();
        var audit = new SqliteAuditLog(db, key);
        var enforcer = new CapabilityEnforcer();
        var trustPin = new TrustPin();
        var spend = new SpendLimiter(db, key, dailyCapUsd: 5m);
        var store = new ConversationStore();
        var gate = new ConfirmationGate();

        // Real registry, REAL SafetyReadiness opened (substrate proven intact) → the dangerous (FsWrite)
        // tool actually registers, proving the §12 gate opens once the substrate is verified.
        var registry = new ToolRegistry(enforcer, new SafetyReadiness(enabled: true));
        registry.Register(new TempScopedTool(realInnerTool, tempRoot, requiresConfirmation));

        var orchestrator = new ReasoningOrchestrator(
            llm, registry, store, new StubReader(), audit, gate, enforcer, spend, trustPin, Options());

        var harness = new Harness
        {
            Orchestrator = orchestrator,
            Store = store,
            Audit = audit,
            Gate = gate,
            Db = db,
            Dir = dir,
            TempRoot = tempRoot,
        };

        // The REAL ConfirmationGate raises this event; the handler records that confirmation was actually
        // requested, then resolves the human decision (approve/deny).
        gate.ConfirmationNeeded += (_, tcs) =>
        {
            harness.GateRaised = true;
            tcs.TrySetResult(approve);
        };

        return harness;
    }
}
