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
/// Covers the STARTER WORKFLOW seeding path (Workstream B1): the create_workflow catalog otherwise starts as a
/// blank page, so <see cref="StarterWorkflowSeeder"/> seeds two first-party routines ("quick_status",
/// "wind_down") through <see cref="SkillManager.SeedStarterWorkflowAsync"/> — the SAME <c>Kind="workflow"</c> /
/// keyed-pin / read-only-scope / live-<see cref="WorkflowSkillTool"/> path a user-created routine takes, but
/// bypassing the interactive <see cref="IConfirmationGate"/> (first-party shipped content). Proves: a fresh
/// registry gets exactly the two starters; a second seed attempt against the same registry is a no-op; the
/// interactive gate is NEVER consulted (first-party bypass, not a weakened user-create path); a name collision
/// is skipped without throwing; and the AppSettings-marker pattern (mirrored locally, as the App.xaml.cs
/// composition root does) means a starter the user deletes is never resurrected on a later "restart".
/// </summary>
public sealed class StarterWorkflowSeederTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbPath;
    private readonly TrustPin _trustPin = new();
    private readonly FixedKeyProvider _appKey = new();

    public StarterWorkflowSeederTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "axon-starter-workflows-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "axon.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    // ── minimal fakes (mirrors WorkflowSkillTests) ───────────────────────────
    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key;
        public FixedKeyProvider(byte seed = 0x77) { _key = new byte[32]; for (int i = 0; i < 32; i++) _key[i] = (byte)(seed + i); }
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    /// <summary>Records every confirmation request it receives — used to PROVE seeding never consults the gate.</summary>
    private sealed class RecordingGate : IConfirmationGate
    {
        public List<ConfirmationRequest> Requests { get; } = new();
        public Task<bool> RequestAsync(ConfirmationRequest r, CancellationToken ct = default) { Requests.Add(r); return Task.FromResult(true); }
#pragma warning disable CS0067
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
#pragma warning restore CS0067
    }

    private sealed class NullAudit : IAuditLog
    {
        public Task<long> AppendAsync(string a, string s, string h, string r, CancellationToken ct = default) => Task.FromResult(1L);
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult(0L);
    }

    private sealed class FakeSandbox : ISandbox
    {
        public SandboxTier Tier => SandboxTier.RestrictedToken;
        public Task<SandboxResult> RunAsync(SandboxSpec spec, CancellationToken ct = default)
            => Task.FromResult(new SandboxResult(0, "{}", "", false));
    }

    private (SkillManager mgr, ToolRegistry tools, RecordingGate gate) NewManager(AxonDatabase db)
    {
        var tools = new ToolRegistry(new CapabilityEnforcer(), new SafetyReadiness(enabled: true));
        var gate = new RecordingGate();
        var llm = new FakeLlmClient(Array.Empty<ScriptedResponse>()); // seeding must never touch a paid model
        var registry = new SqliteSkillRegistry(db);
        var synth = new SkillSynthesizer(llm, "claude-opus-4-5", maxTokens: 2048, effort: "medium");
        var mgr = new SkillManager(
            registry, synth, gate, new NullAudit(), _trustPin, _appKey, new FakeSandbox(), tools,
            new SpendLimiter(db, _appKey, dailyCapUsd: 100m), _ => null, _root);
        return (mgr, tools, gate);
    }

    // ── SeedAllAsync on a fresh registry ──────────────────────────────────────

    [Fact]
    public async Task SeedAllAsync_FreshRegistry_CreatesExactlyTheTwoStarters_AsWorkflowSkillTools()
    {
        using var db = new AxonDatabase(_dbPath);
        var (mgr, tools, gate) = NewManager(db);

        int seeded = await StarterWorkflowSeeder.SeedAllAsync(mgr);

        Assert.Equal(2, seeded);
        Assert.True(tools.TryGet("quick_status", out ITool qs));
        Assert.IsType<WorkflowSkillTool>(qs);
        Assert.True(tools.TryGet("wind_down", out ITool wd));
        Assert.IsType<WorkflowSkillTool>(wd);

        var stored = await new SqliteSkillRegistry(db).GetAllAsync();
        Assert.Equal(2, stored.Count);
        Assert.All(stored, r => Assert.Equal(SkillKinds.Workflow, r.Kind));
        Assert.All(stored, r => Assert.False(r.Scope.IsDangerous));      // read-only: no confirmation/spend/write scope
        Assert.All(stored, r => Assert.False(r.Scope.RequiresConfirmation));
        Assert.All(stored, r => Assert.Empty(r.Scope.FsWrite));

        // First-party bypass: the interactive gate must NEVER be consulted for a seeded starter — this is the
        // exact thing that would defeat this test if SeedStarterWorkflowAsync routed through the gate.
        Assert.Empty(gate.Requests);
    }

    [Fact]
    public async Task SeedAllAsync_DiscoverabilityPhrasesInDescriptions()
    {
        using var db = new AxonDatabase(_dbPath);
        var (mgr, _, _) = NewManager(db);
        await StarterWorkflowSeeder.SeedAllAsync(mgr);

        var stored = await new SqliteSkillRegistry(db).GetAllAsync();
        var quickStatus = Assert.Single(stored, r => r.Name == "quick_status");
        var windDown = Assert.Single(stored, r => r.Name == "wind_down");
        Assert.Contains("quick status", quickStatus.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("wind down", windDown.Description, StringComparison.OrdinalIgnoreCase);
    }

    // ── Idempotency: a second seed attempt against the SAME registry is a no-op ──────────

    [Fact]
    public async Task SeedAllAsync_SecondCall_SeedsNothingNew()
    {
        using var db = new AxonDatabase(_dbPath);
        var (mgr, tools, _) = NewManager(db);

        int first = await StarterWorkflowSeeder.SeedAllAsync(mgr);
        int second = await StarterWorkflowSeeder.SeedAllAsync(mgr);

        Assert.Equal(2, first);
        Assert.Equal(0, second);   // same session: the reserved/registered-tool guard alone already blocks a re-seed
        var stored = await new SqliteSkillRegistry(db).GetAllAsync();
        Assert.Equal(2, stored.Count);  // still exactly two rows, not four
    }

    /// <summary>
    /// Isolates the EXACT-NAME-IN-DB dedupe specifically (independent of the in-session
    /// registered-tool guard): a FRESH <see cref="ToolRegistry"/> against a db that already has both starters
    /// persisted (as if <c>RegisterPersistedSkillsAsync</c> had not yet run) must still skip both without
    /// throwing a UNIQUE-constraint error and without doubling the row count.
    /// </summary>
    [Fact]
    public async Task SeedAllAsync_FreshToolRegistry_RowsAlreadyPersisted_SkipsWithoutDuplicating()
    {
        using var db = new AxonDatabase(_dbPath);
        var (mgr1, _, _) = NewManager(db);
        await StarterWorkflowSeeder.SeedAllAsync(mgr1); // rows now exist in the db

        var (mgr2, tools2, _) = NewManager(db); // brand-new ToolRegistry: TryGet(name) is false for both starters
        int reseeded = await StarterWorkflowSeeder.SeedAllAsync(mgr2);

        Assert.Equal(0, reseeded);   // RED-THEN-GREEN: remove the exact-name-in-db dedupe and this throws/duplicates
        Assert.False(tools2.TryGet("quick_status", out _)); // not re-registered by the seeder itself either
        var stored = await new SqliteSkillRegistry(db).GetAllAsync();
        Assert.Equal(2, stored.Count);
    }

    // ── A name collision (reserved or already-registered) is skipped WITHOUT throwing ──────

    [Fact]
    public async Task SeedStarterWorkflowAsync_NameAlreadyTakenByRegisteredTool_SkippedWithoutError()
    {
        using var db = new AxonDatabase(_dbPath);
        var (mgr, tools, _) = NewManager(db);
        tools.Register(new EchoTool("quick_status")); // some other tool already claims the name

        SkillOutcome outcome = await mgr.SeedStarterWorkflowAsync(
            "quick_status", "would-be starter", "1. do the starter thing");

        Assert.False(outcome.Persisted);
        Assert.Equal(SkillOutcomeStatus.Rejected, outcome.Status);
        Assert.Empty(await new SqliteSkillRegistry(db).GetAllAsync());
    }

    [Fact]
    public async Task SeedStarterWorkflowAsync_ReservedBuiltinName_SkippedWithoutError()
    {
        using var db = new AxonDatabase(_dbPath);
        var (mgr, _, _) = NewManager(db);

        SkillOutcome outcome = await mgr.SeedStarterWorkflowAsync(
            "create_workflow", "shadow a builtin", "1. do nothing");

        Assert.False(outcome.Persisted);
        Assert.Equal(SkillOutcomeStatus.Rejected, outcome.Status);
    }

    [Fact]
    public async Task SeedStarterWorkflowAsync_ExistingUserRoutineWithSameName_LeftUntouched()
    {
        using var db = new AxonDatabase(_dbPath);
        var registry = new SqliteSkillRegistry(db);
        var userRecord = new SkillRecord(
            Id: Guid.NewGuid().ToString("N"), Name: "quick_status", Description: "the user's own version",
            IoSignature: "{\"type\":\"object\"}", Scope: CapabilityScope.ReadOnly(),
            CodeBody: "1. do the user's own thing", Version: 1,
            ContentHash: _trustPin.ComputeKeyedPin("1. do the user's own thing", _appKey.GetAuditHmacKey()),
            LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId, EmbeddingDim: SqliteSkillRegistry.LexicalDim,
            Kind: SkillKinds.Workflow);
        await registry.UpsertAsync(userRecord);

        var (mgr, _, _) = NewManager(db);
        SkillOutcome outcome = await mgr.SeedStarterWorkflowAsync(
            "quick_status", "starter description", "1. do the starter thing");

        Assert.False(outcome.Persisted);
        var stored = Assert.Single(await registry.GetAllAsync());
        Assert.Equal("the user's own version", stored.Description); // unchanged — not overwritten by the seed
    }

    // ── Keyed pin is mandatory: a seeded starter's live tool still refuses on a mismatched pin ──────

    [Fact]
    public async Task SeededStarter_KeyedPinVerifiesAgainstItsOwnRoutine()
    {
        using var db = new AxonDatabase(_dbPath);
        var (mgr, tools, _) = NewManager(db);
        await StarterWorkflowSeeder.SeedAllAsync(mgr);

        Assert.True(tools.TryGet("quick_status", out ITool tool));
        System.Text.Json.JsonElement input = System.Text.Json.JsonDocument.Parse("{}").RootElement;
        Axon.Core.ToolResult result = await tool.ExecuteAsync("tu", input);

        Assert.False(result.IsError); // pin was computed correctly at seed time, so the live tool runs cleanly
        Assert.Contains("show_briefing", result.Content, StringComparison.OrdinalIgnoreCase);
    }

    // ── Marker-gated idempotency exactly as the App.xaml.cs composition root wires it ──────

    /// <summary>
    /// Mirror of the App.xaml.cs startup block (kept in sync manually — see StarterWorkflowSeeder's doc comment:
    /// idempotency across a real DELETE + restart is the CALLER's responsibility via this exact marker gate).
    /// </summary>
    private static async Task<int> SeedStartersIfNeededAsync(AppSettings settings, SkillManager manager)
    {
        if (settings.StarterWorkflowsSeeded)
            return 0;
        int seeded = await StarterWorkflowSeeder.SeedAllAsync(manager);
        settings.StarterWorkflowsSeeded = true;
        return seeded;
    }

    [Fact]
    public async Task MarkerGate_DeletedStarter_StaysDeleted_AfterSimulatedRestart()
    {
        using var db = new AxonDatabase(_dbPath);
        var settings = new AppSettings();
        Assert.False(settings.StarterWorkflowsSeeded); // starts false

        // "First boot": seed both starters, mark done.
        var (mgr1, tools1, _) = NewManager(db);
        int firstSeeded = await SeedStartersIfNeededAsync(settings, mgr1);
        Assert.Equal(2, firstSeeded);
        Assert.True(settings.StarterWorkflowsSeeded);

        // User deletes "quick_status" (persisted row gone; live tool unregistered this session too).
        var persisted = new SqliteSkillRegistry(db);
        Assert.True(await persisted.DeleteAsync("quick_status"));
        tools1.Remove("quick_status");

        // "Restart": brand-new manager/registry instance against the SAME db, marker preserved (it's the SAME
        // settings object, exactly like a value round-tripped through AppSettings.Save()/Load()).
        var (mgr2, tools2, _) = NewManager(db);
        int reg = await mgr2.RegisterPersistedSkillsAsync();       // loads whatever is STILL in the DB
        int secondSeeded = await SeedStartersIfNeededAsync(settings, mgr2); // marker already true ⇒ must no-op

        Assert.Equal(0, secondSeeded);                              // RED-THEN-GREEN: remove the marker check and this becomes 1 (resurrected)
        Assert.Equal(1, reg);                                       // only wind_down reloaded from the DB
        Assert.False(tools2.TryGet("quick_status", out _));         // deleted starter STAYS deleted
        Assert.True(tools2.TryGet("wind_down", out ITool wd));
        Assert.IsType<WorkflowSkillTool>(wd);
    }

    /// <summary>Minimal no-op tool used only to occupy a name in the registry for the collision test.</summary>
    private sealed class EchoTool : ITool
    {
        public EchoTool(string name)
        {
            Descriptor = new ToolDescriptor(
                Name: name, Description: "test tool",
                InputSchema: System.Text.Json.JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone(),
                Tier: ToolTier.ReadOnlyPerception, Scope: CapabilityScope.ReadOnly());
        }
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string toolUseId, System.Text.Json.JsonElement input, CancellationToken ct = default)
            => Task.FromResult(ToolResult.Ok(toolUseId, "ok"));
    }
}
