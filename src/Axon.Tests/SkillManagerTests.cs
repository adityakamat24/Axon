using System.Collections.Concurrent;
using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Skills;
using Axon.Storage;
using Axon.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SkillManager"/> + <see cref="CreateSkillTool"/> (AXON_PRD.md §10.2 / §12 — the full
/// self-extending-skill lifecycle). These are the integration tests that prove the §12 invariants of the
/// CREATE path hold end-to-end against real collaborators where it matters: a REAL <see cref="ToolRegistry"/>
/// (so registration + readiness gating + name uniqueness are the production ones), a REAL
/// <see cref="TrustPin"/>, and a REAL temp-file <see cref="SqliteSkillRegistry"/>. The LLM is the scripted
/// <see cref="FakeLlmClient"/> (no network / no paid API) and the sandbox is a recording
/// <see cref="FakeSandbox"/> so the lifecycle is fully offline and the sandbox-invocation count is assertable.
///
/// <para>Headline assertions: the happy path registers a callable <see cref="SkillTool"/> and audits
/// <c>awaiting_approval</c> → <c>registered</c>; a DECLINE persists/registers nothing AND never reaches the
/// sandbox; a sandbox-test FAILURE never registers (fail-closed); a strong dedupe hit short-circuits BEFORE
/// synthesis; a name collision is surfaced as a message, not a crash; <see cref="SkillManager.RegisterPersistedSkillsAsync"/>
/// registers each pinned skill and SKIPS a pin-mismatched one; and the <c>create_skill</c> meta-tool is
/// REFUSED by a registry whose dangerous-tools readiness is closed.</para>
/// </summary>
public sealed class SkillManagerTests : IDisposable
{
    private const string ReasoningModel = "claude-opus-4-5";

    private readonly string _root;
    private readonly string _dbDir;
    private readonly string _dbPath;
    private readonly TrustPin _trustPin = new();
    // One fixed application key shared by the manager (keyed-pin compute) and the persisted-skill fixtures
    // (keyed-pin seal), so a correctly-sealed skill verifies and a foreign-keyed/tampered one does not.
    private readonly FixedKeyProvider _appKey = new();

    public SkillManagerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "axon-skillmgr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbDir = Path.Combine(_root, "db");
        Directory.CreateDirectory(_dbDir);
        _dbPath = Path.Combine(_dbDir, "axon.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch { /* best-effort temp cleanup */ }
    }

    // ── Recording fakes ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A recording <see cref="ISandbox"/> that returns a preset <see cref="SandboxResult"/> without launching
    /// anything; <see cref="Invocations"/> lets a test assert the §12 property that a declined or otherwise
    /// short-circuited lifecycle never reaches the sandbox.
    /// </summary>
    private sealed class FakeSandbox : ISandbox
    {
        private readonly SandboxResult _result;
        public int Invocations { get; private set; }
        public FakeSandbox(SandboxResult result) => _result = result;
        public SandboxTier Tier => SandboxTier.RestrictedToken;
        public Task<SandboxResult> RunAsync(SandboxSpec spec, CancellationToken ct = default)
        {
            Invocations++;
            return Task.FromResult(_result);
        }
    }

    /// <summary>A confirmation gate that records every request and answers with a preset decision.</summary>
    private sealed class RecordingGate : IConfirmationGate
    {
        private readonly bool _approve;
        public List<ConfirmationRequest> Requests { get; } = new();
        public RecordingGate(bool approve) => _approve = approve;
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(_approve);
        }
        // Unused in these tests (the manager only calls RequestAsync), but part of the interface.
#pragma warning disable CS0067 // event is intentionally unobserved in this recording fake
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
#pragma warning restore CS0067
    }

    /// <summary>Deterministic 32-byte HMAC key so the real <see cref="SpendLimiter"/> is DPAPI-independent.</summary>
    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key;
        public FixedKeyProvider(byte key = 0x42)
        {
            _key = new byte[32];
            for (int i = 0; i < _key.Length; i++)
                _key[i] = (byte)(key + i);
        }
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    /// <summary>An audit log that records the ordered sequence of action tags appended to it.</summary>
    private sealed class RecordingAudit : IAuditLog
    {
        private long _seq;
        public ConcurrentQueue<(string Action, string Scope, string ArgsSha, string Result)> Records { get; } = new();
        public IReadOnlyList<string> Actions => Records.Select(r => r.Action).ToArray();

        public Task<long> AppendAsync(string action, string scope, string argsSha256, string result, CancellationToken ct = default)
        {
            Records.Enqueue((action, scope, argsSha256, result));
            return Task.FromResult(++_seq);
        }
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult(_seq);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────────

    /// <summary>A well-formed synthesized-skill JSON, parameterized by name + the script body.</summary>
    private static string SkillJson(string name, string code, string description = "Doubles the number on stdin.") =>
        $$"""
        {
          "name": "{{name}}",
          "description": "{{description}}",
          "inputSchema": { "type": "object", "properties": { "n": { "type": "number" } }, "required": ["n"] },
          "code": "{{code}}",
          "scope": {
            "requiresConfirmation": false,
            "spendsMoney": false,
            "fsRead": [],
            "fsWrite": ["<WORKSPACE>"],
            "netHosts": [],
            "touchesUntrustedContent": false
          },
          "exampleInput": { "n": 21 },
          "ioSignature": "{n:number} -> {doubled:number}"
        }
        """;

    private static string Fenced(string json) => "```json\n" + json + "\n```";

    /// <summary>A FakeLlmClient scripted to synthesize ONE skill from the given JSON.</summary>
    private static FakeLlmClient SynthesizeOnce(string skillJson) =>
        new(FakeLlmClient.Text(Fenced(skillJson)));

    private SkillSynthesizer NewSynth(FakeLlmClient fake) =>
        new(fake, ReasoningModel, maxTokens: 4096, effort: "high");

    private static ToolRegistry OpenRegistry() =>
        new(new CapabilityEnforcer(), new SafetyReadiness(enabled: true));

    private SkillManager NewManager(
        AxonDatabase db,
        FakeLlmClient llm,
        ISandbox sandbox,
        IConfirmationGate gate,
        IAuditLog audit,
        IToolRegistry toolRegistry,
        ISpendLimiter? spend = null,
        IReadOnlyList<string>? realFileRoots = null)
    {
        var registry = new SqliteSkillRegistry(db);
        // High cap by default so the §12 synthesis spend gate is satisfied and these tests exercise the
        // rest of the lifecycle unaffected; the spend-cap test passes its own at-cap limiter explicitly.
        return new SkillManager(
            registry, NewSynth(llm), gate, audit, _trustPin, _appKey, sandbox, toolRegistry,
            spend ?? new SpendLimiter(db, _appKey, dailyCapUsd: 100m),
            scope => null, _root, realFileRoots);
    }

    /// <summary>A sandbox that reports a CLEAN run (the sandbox-test passes).</summary>
    private static FakeSandbox CleanSandbox() =>
        new(new SandboxResult(ExitCode: 0, Stdout: "{\"doubled\":42}", Stderr: "", ScopeViolated: false));

    // ── Happy path ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CreateSkill_HappyPath_RegistersCallableTool_AndAuditsApprovalThenRegistered()
    {
        using var db = new AxonDatabase(_dbPath);
        var llm = SynthesizeOnce(SkillJson("double_number", "exit 0"));
        var sandbox = CleanSandbox();
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        string outcome = await manager.CreateSkillAsync("double a number for me");

        // The skill became a live, callable tool this session.
        Assert.Contains("double_number", outcome, StringComparison.Ordinal);
        Assert.True(tools.TryGet("double_number", out ITool registered));
        Assert.Equal(ToolTier.KnownSkill, registered.Descriptor.Tier);

        // It was persisted with the JSON-Schema input contract (so the tool advertises a real schema).
        var stored = await new SqliteSkillRegistry(db).SearchAsync("double number", 3);
        Assert.Contains(stored, s => s.Name == "double_number");

        // The sandbox-test actually ran (exactly once, the test probe).
        Assert.Equal(1, sandbox.Invocations);

        // The gate saw the rich approval request (code preview + scope + review path), referencing create_skill.
        var req = Assert.Single(gate.Requests);
        Assert.Equal(CreateSkillTool.ToolName, req.ToolName);
        Assert.Contains("double_number", req.Title, StringComparison.Ordinal);
        Assert.Contains("Permissions", req.Detail, StringComparison.Ordinal);

        // Audit sequence: awaiting_approval BEFORE the sandbox test, registered at the end. No decline/fail tags.
        IReadOnlyList<string> actions = audit.Actions;
        int approvalIdx = IndexOfSuffix(actions, ":awaiting_approval");
        int registeredIdx = IndexOfSuffix(actions, ":registered");
        Assert.True(approvalIdx >= 0, "expected an awaiting_approval audit record");
        Assert.True(registeredIdx > approvalIdx, "expected registered to follow awaiting_approval");
        Assert.DoesNotContain(actions, a => a.EndsWith(":declined", StringComparison.Ordinal));
        Assert.DoesNotContain(actions, a => a.EndsWith(":sandbox_test_failed", StringComparison.Ordinal));
    }

    // ── Declined: nothing persisted/registered, sandbox NEVER reached ────────────────────────────────

    [Fact]
    public async Task CreateSkill_Declined_DoesNotRegisterOrPersist_AndNeverRunsSandbox()
    {
        using var db = new AxonDatabase(_dbPath);
        var llm = SynthesizeOnce(SkillJson("double_number", "exit 0"));
        var sandbox = CleanSandbox();
        var gate = new RecordingGate(approve: false);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        string outcome = await manager.CreateSkillAsync("double a number");

        Assert.Contains("cancelled", outcome, StringComparison.OrdinalIgnoreCase);
        // Not callable, not persisted.
        Assert.False(tools.TryGet("double_number", out _));
        Assert.Empty(await new SqliteSkillRegistry(db).GetAllAsync());
        // §12: a declined skill is NEVER sandbox-tested.
        Assert.Equal(0, sandbox.Invocations);
        // Audited as declined, after awaiting_approval, and never registered.
        Assert.Contains(audit.Actions, a => a.EndsWith(":declined", StringComparison.Ordinal));
        Assert.DoesNotContain(audit.Actions, a => a.EndsWith(":registered", StringComparison.Ordinal));
    }

    // ── Sandbox-test failure: never registered (fail-closed) ─────────────────────────────────────────

    [Fact]
    public async Task CreateSkill_SandboxTestFails_DoesNotRegister_AndAuditsFailure()
    {
        using var db = new AxonDatabase(_dbPath);
        var llm = SynthesizeOnce(SkillJson("broken_skill", "exit 7"));
        // A non-zero exit from the test run is a failed sandbox test.
        var sandbox = new FakeSandbox(new SandboxResult(ExitCode: 7, Stdout: "", Stderr: "boom", ScopeViolated: false));
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        string outcome = await manager.CreateSkillAsync("do a broken thing");

        Assert.Contains("sandbox test", outcome, StringComparison.OrdinalIgnoreCase);
        // The test ran, but the skill was NOT registered or persisted.
        Assert.Equal(1, sandbox.Invocations);
        Assert.False(tools.TryGet("broken_skill", out _));
        Assert.Empty(await new SqliteSkillRegistry(db).GetAllAsync());
        Assert.Contains(audit.Actions, a => a.EndsWith(":sandbox_test_failed", StringComparison.Ordinal));
        Assert.DoesNotContain(audit.Actions, a => a.EndsWith(":registered", StringComparison.Ordinal));
    }

    // ── Spend cap reached: refuses BEFORE synthesis, never calls the paid model ──────────────────────

    [Fact]
    public async Task CreateSkill_SpendCapReached_RefusesWithoutSynthesizing_AndAuditsSpendCap()
    {
        using var db = new AxonDatabase(_dbPath);
        // A SpendLimiter whose daily cap is 0 → any positive synthesis reservation exceeds it, so the §12
        // gate denies BEFORE the paid Opus synthesizer runs. The LLM is scripted with ZERO responses: if
        // synthesis were attempted, FakeLlmClient.StreamAsync would throw — proving it is never called.
        var atCap = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 0m);
        var llm = new FakeLlmClient(Array.Empty<ScriptedResponse>());
        var sandbox = CleanSandbox();
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools, atCap);

        string outcome = await manager.CreateSkillAsync("double a number for me");

        // The cap message is returned, and nothing was synthesized, approved, sandbox-tested, or registered.
        Assert.Contains("spend cap", outcome, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(llm.ReceivedRequests);           // the paid synthesizer was NEVER called
        Assert.Empty(gate.Requests);
        Assert.Equal(0, sandbox.Invocations);
        Assert.False(tools.TryGet("double_number", out _));
        Assert.Empty(await new SqliteSkillRegistry(db).GetAllAsync());
        // Audited as spend_cap_reached; never reached awaiting_approval or registered.
        Assert.Contains(audit.Actions, a => a.EndsWith(":spend_cap_reached", StringComparison.Ordinal));
        Assert.DoesNotContain(audit.Actions, a => a.EndsWith(":awaiting_approval", StringComparison.Ordinal));
        Assert.DoesNotContain(audit.Actions, a => a.EndsWith(":registered", StringComparison.Ordinal));
    }

    // ── Dedupe hit: short-circuits BEFORE synthesis ──────────────────────────────────────────────────

    [Fact]
    public async Task CreateSkill_DedupeHit_ReturnsExisting_WithoutSynthesizing()
    {
        using var db = new AxonDatabase(_dbPath);
        // Seed an existing skill whose name shares a term with the request.
        var seedRegistry = new SqliteSkillRegistry(db);
        await seedRegistry.UpsertAsync(new SkillRecord(
            Id: "seed-1", Name: "convert_png_to_jpg", Description: "Convert PNG images to JPG.",
            IoSignature: """{ "type": "object" }""",
            Scope: CapabilityScope.ReadOnly(), CodeBody: "exit 0", Version: 1,
            ContentHash: _trustPin.ComputeContentHash("exit 0"), LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId, EmbeddingDim: SqliteSkillRegistry.LexicalDim));

        // The LLM is scripted with NO responses: if synthesis were attempted, FakeLlmClient would throw.
        var llm = new FakeLlmClient(Array.Empty<ScriptedResponse>());
        var sandbox = CleanSandbox();
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        string outcome = await manager.CreateSkillAsync("convert png files to jpg");

        Assert.Contains("convert_png_to_jpg", outcome, StringComparison.Ordinal);
        Assert.Contains("already", outcome, StringComparison.OrdinalIgnoreCase);
        // No synthesis (the LLM was never called), no gate, no sandbox.
        Assert.Empty(llm.ReceivedRequests);
        Assert.Empty(gate.Requests);
        Assert.Equal(0, sandbox.Invocations);
        Assert.Contains(audit.Actions, a => a.EndsWith(":duplicate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateSkill_StopwordOnlyNameOverlap_DoesNotFalseDedupe_AndSynthesizes()
    {
        using var db = new AxonDatabase(_dbPath);
        // Seed a skill named "png_to_jpg" — it tokenizes to png/to/jpg. The request shares ONLY the stopword
        // "to" with that name. The old dedupe matched on any shared name token, so EVERY "...to..." request
        // false-matched this skill and short-circuited synthesis ("keeps returning the PNG converter result").
        var seed = new SqliteSkillRegistry(db);
        await seed.UpsertAsync(new SkillRecord(
            Id: "seed-png", Name: "png_to_jpg", Description: "Convert a PNG to a JPG.",
            IoSignature: """{ "type": "object" }""",
            Scope: CapabilityScope.ReadOnly(), CodeBody: "exit 0", Version: 1,
            ContentHash: _trustPin.ComputeContentHash("exit 0"), LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId, EmbeddingDim: SqliteSkillRegistry.LexicalDim));

        var llm = SynthesizeOnce(SkillJson("open_claude_session", "exit 0"));
        var sandbox = CleanSandbox();
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        // Shares only "to" with png_to_jpg → must NOT dedupe; synthesis proceeds.
        string outcome = await manager.CreateSkillAsync("open terminal to start a claude session");

        Assert.DoesNotContain("png_to_jpg", outcome, StringComparison.Ordinal);
        Assert.NotEmpty(llm.ReceivedRequests);   // the LLM WAS called → no false dedupe short-circuit
        Assert.DoesNotContain(audit.Actions, a => a.EndsWith(":duplicate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateSkill_FileTransform_SubstitutesUserFilesTokenToGrantedRoots()
    {
        using var db = new AxonDatabase(_dbPath);
        string[] roots = { Path.Combine(_root, "home"), Path.Combine(_root, "ddrive") };

        // A synthesized FILE-TRANSFORM skill: source/destination schema + scope declared with the <USERFILES>
        // token. The manager must substitute that token to the granted roots in the PERSISTED scope, so the §12
        // enforcer later admits real source/destination paths within those roots.
        string fileSkillJson =
            """
            {
              "name": "shrink_image",
              "description": "Resizes an image.",
              "inputSchema": { "type": "object", "properties": { "source": { "type": "string" }, "destination": { "type": "string" } }, "required": ["source", "destination"] },
              "code": "exit 0",
              "scope": { "requiresConfirmation": false, "spendsMoney": false, "fsRead": ["<USERFILES>"], "fsWrite": ["<USERFILES>"], "netHosts": [], "touchesUntrustedContent": false },
              "exampleInput": { "source": "C:/axon-sample/in.png", "destination": "C:/axon-sample/out.png" },
              "ioSignature": "{source:path, destination:path} -> {destination:path}"
            }
            """;
        var llm = SynthesizeOnce(fileSkillJson);
        var sandbox = CleanSandbox();
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools, realFileRoots: roots);

        string outcome = await manager.CreateSkillAsync("resize an image for me");

        Assert.Contains("shrink_image", outcome, StringComparison.Ordinal);
        var stored = Assert.Single(await new SqliteSkillRegistry(db).GetAllAsync());
        // <USERFILES> expanded to the granted roots, and the literal token is gone.
        Assert.DoesNotContain("<USERFILES>", stored.Scope.FsWrite);
        Assert.Equal(roots, stored.Scope.FsWrite);
        Assert.Equal(roots, stored.Scope.FsRead);
    }

    // ── EditSkillAsync: the missing edit/replace path ────────────────────────────────────────────────

    /// <summary>Seeds a persisted, KEYED-pinned skill (so RegisterPersistedSkillsAsync will register it live).</summary>
    private async Task SeedRegisteredSkill(AxonDatabase db, string name, string id = "seed-edit", int version = 1)
    {
        const string code = "$in = [Console]::In.ReadToEnd() | ConvertFrom-Json\nexit 0";
        await new SqliteSkillRegistry(db).UpsertAsync(new SkillRecord(
            Id: id, Name: name, Description: "Original behavior.",
            IoSignature: """{ "type": "object", "properties": { "n": { "type": "number" } } }""",
            Scope: CapabilityScope.ReadOnly(), CodeBody: code, Version: version,
            ContentHash: _trustPin.ComputeKeyedPin(code, _appKey.GetAuditHmacKey()), LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId, EmbeddingDim: SqliteSkillRegistry.LexicalDim));
    }

    [Fact]
    public async Task EditSkill_HappyPath_ReusesId_BumpsVersion_AndReplacesLiveTool()
    {
        using var db = new AxonDatabase(_dbPath);
        await SeedRegisteredSkill(db, "greet_user", id: "greet-id", version: 1);

        var llm = SynthesizeOnce(SkillJson("greet_user", "exit 0", description: "Greets, and now also says goodbye."));
        var sandbox = CleanSandbox();
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        // Register the seeded skill as a live tool first, so the edit exercises the in-place Replace path.
        int persisted = await manager.RegisterPersistedSkillsAsync();
        Assert.Equal(1, persisted);
        Assert.True(tools.TryGet("greet_user", out ITool before));

        string outcome = await manager.EditSkillAsync("greet_user", "also say goodbye at the end");

        Assert.Contains("Updated", outcome, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("v2", outcome, StringComparison.OrdinalIgnoreCase);
        // The DB row was updated IN PLACE: same id, version bumped, no second row.
        var stored = Assert.Single(await new SqliteSkillRegistry(db).GetAllAsync());
        Assert.Equal("greet-id", stored.Id);
        Assert.Equal("greet_user", stored.Name);
        Assert.Equal(2, stored.Version);
        // The live tool was swapped (a new instance), and there is still exactly ONE greet_user tool.
        Assert.True(tools.TryGet("greet_user", out ITool after));
        Assert.NotSame(before, after);
        Assert.Single(tools.Descriptors, d => d.Name == "greet_user");
        Assert.Contains(audit.Actions, a => a.EndsWith(":updated", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EditSkill_UnknownName_ReportsAndDoesNotSynthesize()
    {
        using var db = new AxonDatabase(_dbPath);
        // No responses scripted: if synthesis were attempted, FakeLlmClient would throw.
        var llm = new FakeLlmClient(Array.Empty<ScriptedResponse>());
        var sandbox = CleanSandbox();
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        string outcome = await manager.EditSkillAsync("nonexistent_skill", "change it");

        Assert.Contains("no skill named", outcome, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(llm.ReceivedRequests);   // never synthesized
        Assert.Empty(gate.Requests);
        Assert.Contains(audit.Actions, a => a.EndsWith(":not_found", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EditSkill_SandboxTestFails_IsFailClosed_LeavesExistingVersionIntact()
    {
        using var db = new AxonDatabase(_dbPath);
        await SeedRegisteredSkill(db, "do_thing", id: "do-id", version: 1);

        var llm = SynthesizeOnce(SkillJson("do_thing", "exit 7", description: "A broken edit."));
        var sandbox = new FakeSandbox(new SandboxResult(ExitCode: 7, Stdout: "", Stderr: "boom", ScopeViolated: false));
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);
        await manager.RegisterPersistedSkillsAsync();

        string outcome = await manager.EditSkillAsync("do_thing", "make it break");

        Assert.Contains("FAILED its sandbox test", outcome, StringComparison.OrdinalIgnoreCase);
        // FAIL-CLOSED: the DB row is UNCHANGED (still v1), and no :updated was audited.
        var stored = Assert.Single(await new SqliteSkillRegistry(db).GetAllAsync());
        Assert.Equal(1, stored.Version);
        Assert.Contains(audit.Actions, a => a.EndsWith(":sandbox_test_failed", StringComparison.Ordinal));
        Assert.DoesNotContain(audit.Actions, a => a.EndsWith(":updated", StringComparison.Ordinal));
    }

    // ── DeleteSkillAsync: removes the row + unregisters the live tool ─────────────────────────────────

    [Fact]
    public async Task DeleteSkill_RemovesRow_AndUnregistersLiveTool()
    {
        using var db = new AxonDatabase(_dbPath);
        await SeedRegisteredSkill(db, "old_thing", id: "old-id", version: 1);

        var llm = new FakeLlmClient(Array.Empty<ScriptedResponse>()); // delete runs no model
        var sandbox = CleanSandbox();
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);
        await manager.RegisterPersistedSkillsAsync();
        Assert.True(tools.TryGet("old_thing", out _));

        string outcome = await manager.DeleteSkillAsync("old_thing");

        Assert.Contains("Deleted", outcome, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await new SqliteSkillRegistry(db).GetAllAsync());  // row gone
        Assert.False(tools.TryGet("old_thing", out _));                // live tool unregistered
        Assert.Empty(llm.ReceivedRequests);                            // no synthesis
        Assert.Contains(audit.Actions, a => a.EndsWith(":removed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeleteSkill_UnknownName_ReportsNotFound()
    {
        using var db = new AxonDatabase(_dbPath);
        var llm = new FakeLlmClient(Array.Empty<ScriptedResponse>());
        var sandbox = CleanSandbox();
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        string outcome = await manager.DeleteSkillAsync("nonexistent");

        Assert.Contains("no skill named", outcome, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(audit.Actions, a => a.EndsWith(":not_found", StringComparison.Ordinal));
    }

    // ── Name collision: surfaced as a message, not a crash ───────────────────────────────────────────

    [Fact]
    public async Task CreateSkill_NameCollision_OnUpsert_IsSurfaced_NotThrown()
    {
        using var db = new AxonDatabase(_dbPath);
        // Pre-seed a DIFFERENT-id skill that already owns the name the synthesizer will propose. Give it a
        // description with NO terms overlapping the request, so the dedupe search does not short-circuit and
        // the lifecycle reaches the upsert where the UNIQUE-name collision actually bites.
        var seedRegistry = new SqliteSkillRegistry(db);
        await seedRegistry.UpsertAsync(new SkillRecord(
            Id: "other-id", Name: "double_number", Description: "Reticulates splines.",
            IoSignature: """{ "type": "object" }""",
            Scope: CapabilityScope.ReadOnly(), CodeBody: "exit 0", Version: 1,
            ContentHash: _trustPin.ComputeContentHash("exit 0"), LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId, EmbeddingDim: SqliteSkillRegistry.LexicalDim));

        var llm = SynthesizeOnce(SkillJson("double_number", "exit 0"));
        var sandbox = CleanSandbox();
        var gate = new RecordingGate(approve: true);
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        // Must NOT throw — the collision is reported as an outcome string.
        string outcome = await manager.CreateSkillAsync("multiply something by two");

        Assert.Contains("double_number", outcome, StringComparison.Ordinal);
        Assert.Contains("already", outcome, StringComparison.OrdinalIgnoreCase);
        // The colliding new skill was not made callable (only the pre-seeded other-id skill exists).
        Assert.False(tools.TryGet("double_number", out _));
        Assert.Contains(audit.Actions, a => a.EndsWith(":name_collision", StringComparison.Ordinal));
    }

    // ── RegisterPersistedSkillsAsync: registers each pinned skill, SKIPS a pin-mismatch ──────────────

    [Fact]
    public async Task RegisterPersistedSkills_RegistersPinned_SkipsMismatched()
    {
        using var db = new AxonDatabase(_dbPath);
        var registry = new SqliteSkillRegistry(db);

        // A correctly-KEYED skill (sealed under the manager's app key → verifies → registers).
        const string goodCode = "$in = [Console]::In.ReadToEnd() | ConvertFrom-Json\nexit 0";
        await registry.UpsertAsync(new SkillRecord(
            Id: "good", Name: "good_skill", Description: "A valid pinned skill.",
            IoSignature: """{ "type": "object" }""",
            Scope: CapabilityScope.ReadOnly(), CodeBody: goodCode, Version: 1,
            ContentHash: _trustPin.ComputeKeyedPin(goodCode, _appKey.GetAuditHmacKey()), LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId, EmbeddingDim: SqliteSkillRegistry.LexicalDim));

        // A tampered skill: its keyed pin was sealed over a DIFFERENT body (it mutated since approval).
        await registry.UpsertAsync(new SkillRecord(
            Id: "bad", Name: "tampered_skill", Description: "Its body no longer matches the pin.",
            IoSignature: """{ "type": "object" }""",
            Scope: CapabilityScope.ReadOnly(), CodeBody: "Write-Output 'mutated'; exit 0", Version: 1,
            ContentHash: _trustPin.ComputeKeyedPin("a totally different approved body", _appKey.GetAuditHmacKey()),
            LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId, EmbeddingDim: SqliteSkillRegistry.LexicalDim));

        // A foreign-key skill: a valid keyed pin over its OWN body, but sealed under a DIFFERENT app key —
        // exactly the M3 threat (a tamperer who can recompute a bare SHA-256 cannot forge this without our key).
        const string foreignCode = "exit 0";
        await registry.UpsertAsync(new SkillRecord(
            Id: "foreign", Name: "foreign_key_skill", Description: "Pinned under a different machine's key.",
            IoSignature: """{ "type": "object" }""",
            Scope: CapabilityScope.ReadOnly(), CodeBody: foreignCode, Version: 1,
            ContentHash: _trustPin.ComputeKeyedPin(foreignCode, new FixedKeyProvider(key: 0x99).GetAuditHmacKey()),
            LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId, EmbeddingDim: SqliteSkillRegistry.LexicalDim));

        var sandbox = CleanSandbox();
        var tools = OpenRegistry();
        var manager = new SkillManager(
            registry, NewSynth(new FakeLlmClient(Array.Empty<ScriptedResponse>())),
            new RecordingGate(approve: true), new RecordingAudit(), _trustPin, _appKey, sandbox, tools,
            new SpendLimiter(db, _appKey, dailyCapUsd: 100m), scope => null, _root);

        int count = await manager.RegisterPersistedSkillsAsync();

        Assert.Equal(1, count);
        Assert.True(tools.TryGet("good_skill", out _));
        // §12 layer 4: the tampered skill was SKIPPED, never registered.
        Assert.False(tools.TryGet("tampered_skill", out _));
        // A pin sealed under a foreign key is also refused — keying makes the pin tamper-evident.
        Assert.False(tools.TryGet("foreign_key_skill", out _));
    }

    // ── Readiness gating: create_skill is REFUSED by a closed registry ───────────────────────────────

    [Fact]
    public void CreateSkillTool_IsDangerous_AndRefusedWhenDangerousToolsDisabled()
    {
        using var db = new AxonDatabase(_dbPath);
        var manager = NewManager(
            db, new FakeLlmClient(Array.Empty<ScriptedResponse>()), CleanSandbox(),
            new RecordingGate(approve: true), new RecordingAudit(), OpenRegistry());

        var tool = SkillToolFactory.CreateCreateSkillTool(manager, _root);

        // The meta-tool honestly declares FsWrite (the workspace) → its scope is dangerous → readiness-gated.
        Assert.True(tool.Descriptor.Scope.IsDangerous);
        Assert.Equal(CreateSkillTool.ToolName, tool.Descriptor.Name);
        Assert.False(tool.Descriptor.Scope.RequiresConfirmation, "the manager owns the approval; no double prompt");

        // A CLOSED registry (dangerous tools disabled) must REFUSE to register it.
        var closed = new ToolRegistry(new CapabilityEnforcer(), new DefaultSafetyReadiness());
        Assert.Throws<InvalidOperationException>(() => closed.Register(tool));

        // An OPEN registry accepts it (and it is callable).
        var open = OpenRegistry();
        open.Register(tool);
        Assert.True(open.TryGet(CreateSkillTool.ToolName, out _));
    }

    // ── create_skill input handling ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CreateSkillTool_RelaysCapability_AndReturnsManagerOutcome()
    {
        using var db = new AxonDatabase(_dbPath);
        var llm = SynthesizeOnce(SkillJson("double_number", "exit 0"));
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, CleanSandbox(), new RecordingGate(approve: true), new RecordingAudit(), tools);
        var tool = new CreateSkillTool(manager, _root);

        var input = JsonDocument.Parse("""{ "capability": "double a number" }""").RootElement;
        ToolResult r = await tool.ExecuteAsync("tu-1", input, CancellationToken.None);

        Assert.False(r.IsError);
        Assert.Contains("double_number", r.Content, StringComparison.Ordinal);
        Assert.True(tools.TryGet("double_number", out _));
    }

    [Fact]
    public async Task CreateSkillTool_MissingCapability_IsError()
    {
        using var db = new AxonDatabase(_dbPath);
        var manager = NewManager(
            db, new FakeLlmClient(Array.Empty<ScriptedResponse>()), CleanSandbox(),
            new RecordingGate(approve: true), new RecordingAudit(), OpenRegistry());
        var tool = new CreateSkillTool(manager, _root);

        ToolResult r = await tool.ExecuteAsync("tu-2", JsonDocument.Parse("{}").RootElement, CancellationToken.None);

        Assert.True(r.IsError);
        Assert.Contains("capability", r.Content, StringComparison.OrdinalIgnoreCase);
    }

    // ── ctor guards ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Manager_Ctor_RejectsNullArguments()
    {
        using var db = new AxonDatabase(_dbPath);
        var registry = new SqliteSkillRegistry(db);
        var synth = NewSynth(new FakeLlmClient(Array.Empty<ScriptedResponse>()));
        var gate = new RecordingGate(true);
        var audit = new RecordingAudit();
        var sandbox = CleanSandbox();
        var tools = OpenRegistry();
        var spend = new SpendLimiter(db, _appKey, dailyCapUsd: 100m);
        Func<CapabilityScope, IEgressBroker?> egress = _ => null;

        Assert.Throws<ArgumentNullException>(() => new SkillManager(null!, synth, gate, audit, _trustPin, _appKey, sandbox, tools, spend, egress, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillManager(registry, null!, gate, audit, _trustPin, _appKey, sandbox, tools, spend, egress, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillManager(registry, synth, null!, audit, _trustPin, _appKey, sandbox, tools, spend, egress, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillManager(registry, synth, gate, null!, _trustPin, _appKey, sandbox, tools, spend, egress, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillManager(registry, synth, gate, audit, null!, _appKey, sandbox, tools, spend, egress, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillManager(registry, synth, gate, audit, _trustPin, null!, sandbox, tools, spend, egress, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillManager(registry, synth, gate, audit, _trustPin, _appKey, null!, tools, spend, egress, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillManager(registry, synth, gate, audit, _trustPin, _appKey, sandbox, null!, spend, egress, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillManager(registry, synth, gate, audit, _trustPin, _appKey, sandbox, tools, null!, egress, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillManager(registry, synth, gate, audit, _trustPin, _appKey, sandbox, tools, spend, null!, _root));
        Assert.Throws<ArgumentException>(() => new SkillManager(registry, synth, gate, audit, _trustPin, _appKey, sandbox, tools, spend, egress, "  "));
    }

    [Fact]
    public void CreateSkillTool_Ctor_RejectsNullArguments()
    {
        using var db = new AxonDatabase(_dbPath);
        var manager = NewManager(
            db, new FakeLlmClient(Array.Empty<ScriptedResponse>()), CleanSandbox(),
            new RecordingGate(true), new RecordingAudit(), OpenRegistry());

        Assert.Throws<ArgumentNullException>(() => new CreateSkillTool(null!, _root));
        Assert.Throws<ArgumentException>(() => new CreateSkillTool(manager, "  "));
    }

    // ── helper ─────────────────────────────────────────────────────────────────────────────────────

    private static int IndexOfSuffix(IReadOnlyList<string> actions, string suffix)
    {
        for (int i = 0; i < actions.Count; i++)
            if (actions[i].EndsWith(suffix, StringComparison.Ordinal))
                return i;
        return -1;
    }
}
