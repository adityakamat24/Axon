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
/// Regression cover for A4 finding 4 (skills outcome truthfulness): <see cref="SkillManager.CreateSkillAsync"/>
/// must return a <see cref="SkillOutcome"/> whose <see cref="SkillOutcome.Persisted"/> is TRUE only when a skill
/// was actually written, and <see cref="CreateSkillTool"/> must map every non-persisted outcome to an ERROR
/// <see cref="ToolResult"/> so the tool loop logs ✗ and the model relays the real reason — instead of the old
/// behaviour where dedupe/spend-cap/decline/sandbox-failure all returned a success-shaped string and the user
/// was told the skill was created when nothing persisted.
/// </summary>
public sealed class SkillOutcomeTests : IDisposable
{
    private const string Model = "claude-opus-4-5";
    private readonly string _root;
    private readonly string _dbPath;
    private readonly TrustPin _trustPin = new();
    private readonly FixedKeyProvider _appKey = new();

    public SkillOutcomeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "axon-skilloutcome-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "axon.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    // ── fakes ────────────────────────────────────────────────────────────────
    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key;
        public FixedKeyProvider(byte seed = 0x42) { _key = new byte[32]; for (int i = 0; i < 32; i++) _key[i] = (byte)(seed + i); }
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    private sealed class RecordingGate : IConfirmationGate
    {
        private readonly bool _approve;
        public RecordingGate(bool approve) => _approve = approve;
        public Task<bool> RequestAsync(ConfirmationRequest r, CancellationToken ct = default) => Task.FromResult(_approve);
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
        private readonly SandboxResult _result;
        public FakeSandbox(SandboxResult result) => _result = result;
        public SandboxTier Tier => SandboxTier.RestrictedToken;
        public Task<SandboxResult> RunAsync(SandboxSpec spec, CancellationToken ct = default) => Task.FromResult(_result);
    }

    private static string SkillJson(string name, string code) =>
        $$"""
        {
          "name": "{{name}}",
          "description": "Doubles the number on stdin.",
          "inputSchema": { "type": "object", "properties": { "n": { "type": "number" } }, "required": ["n"] },
          "code": "{{code}}",
          "scope": { "requiresConfirmation": false, "spendsMoney": false, "fsRead": [], "fsWrite": ["<WORKSPACE>"], "netHosts": [], "touchesUntrustedContent": false },
          "exampleInput": { "n": 21 },
          "ioSignature": "{n:number} -> {doubled:number}"
        }
        """;

    private SkillManager NewManager(AxonDatabase db, FakeLlmClient llm, ISandbox sandbox, bool approve, ISpendLimiter? spend = null)
    {
        var registry = new SqliteSkillRegistry(db);
        var synth = new SkillSynthesizer(llm, Model, maxTokens: 4096, effort: "high");
        var tools = new ToolRegistry(new CapabilityEnforcer(), new SafetyReadiness(enabled: true));
        return new SkillManager(
            registry, synth, new RecordingGate(approve), new NullAudit(), _trustPin, _appKey, sandbox, tools,
            spend ?? new SpendLimiter(db, _appKey, dailyCapUsd: 100m), _ => null, _root);
    }

    private static FakeLlmClient SynthesizeOnce(string skillJson) => new(FakeLlmClient.Text("```json\n" + skillJson + "\n```"));
    private static FakeSandbox CleanSandbox() => new(new SandboxResult(ExitCode: 0, Stdout: "{\"doubled\":42}", Stderr: "", ScopeViolated: false));

    // ── Manager outcomes ──────────────────────────────────────────────────────

    [Fact]
    public async Task CreateSkill_HappyPath_IsPersisted()
    {
        using var db = new AxonDatabase(_dbPath);
        var mgr = NewManager(db, SynthesizeOnce(SkillJson("double_number", "exit 0")), CleanSandbox(), approve: true);

        SkillOutcome outcome = await mgr.CreateSkillAsync("double a number");

        Assert.True(outcome.Persisted);
        Assert.Equal(SkillOutcomeStatus.Persisted, outcome.Status);
    }

    [Fact]
    public async Task CreateSkill_Declined_IsRejected_WithDoNotRetry()
    {
        using var db = new AxonDatabase(_dbPath);
        var mgr = NewManager(db, SynthesizeOnce(SkillJson("double_number", "exit 0")), CleanSandbox(), approve: false);

        SkillOutcome outcome = await mgr.CreateSkillAsync("double a number");

        Assert.False(outcome.Persisted);
        Assert.Equal(SkillOutcomeStatus.Rejected, outcome.Status);
        Assert.Contains("Do NOT retry", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateSkill_SandboxFailure_IsFailed()
    {
        using var db = new AxonDatabase(_dbPath);
        var badSandbox = new FakeSandbox(new SandboxResult(ExitCode: 7, Stdout: "", Stderr: "boom", ScopeViolated: false));
        var mgr = NewManager(db, SynthesizeOnce(SkillJson("broken_skill", "exit 7")), badSandbox, approve: true);

        SkillOutcome outcome = await mgr.CreateSkillAsync("do a broken thing");

        Assert.False(outcome.Persisted);
        Assert.Equal(SkillOutcomeStatus.Failed, outcome.Status);
    }

    [Fact]
    public async Task CreateSkill_SpendCapReached_IsRejected()
    {
        using var db = new AxonDatabase(_dbPath);
        var atCap = new SpendLimiter(db, _appKey, dailyCapUsd: 0m);
        // Empty LLM: if synthesis were reached it would throw — proving the cap short-circuits first.
        var mgr = NewManager(db, new FakeLlmClient(Array.Empty<ScriptedResponse>()), CleanSandbox(), approve: true, spend: atCap);

        SkillOutcome outcome = await mgr.CreateSkillAsync("double a number");

        Assert.False(outcome.Persisted);
        Assert.Equal(SkillOutcomeStatus.Rejected, outcome.Status);
        Assert.Contains("spend cap", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateSkill_DedupeHit_IsRejected()
    {
        using var db = new AxonDatabase(_dbPath);
        await new SqliteSkillRegistry(db).UpsertAsync(new SkillRecord(
            Id: "seed-1", Name: "convert_png_to_jpg", Description: "Convert PNG images to JPG.",
            IoSignature: """{ "type": "object" }""", Scope: CapabilityScope.ReadOnly(), CodeBody: "exit 0", Version: 1,
            ContentHash: _trustPin.ComputeContentHash("exit 0"), LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId, EmbeddingDim: SqliteSkillRegistry.LexicalDim));
        // Empty LLM: a dedupe hit must short-circuit BEFORE synthesis.
        var mgr = NewManager(db, new FakeLlmClient(Array.Empty<ScriptedResponse>()), CleanSandbox(), approve: true);

        SkillOutcome outcome = await mgr.CreateSkillAsync("convert png files to jpg");

        Assert.False(outcome.Persisted);
        Assert.Equal(SkillOutcomeStatus.Rejected, outcome.Status);
        Assert.Contains("already", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ── Tool mapping (log ✓ vs ✗) ─────────────────────────────────────────────

    [Fact]
    public async Task CreateSkillTool_Declined_ReturnsErrorResult()
    {
        using var db = new AxonDatabase(_dbPath);
        var mgr = NewManager(db, SynthesizeOnce(SkillJson("double_number", "exit 0")), CleanSandbox(), approve: false);
        var tool = new CreateSkillTool(mgr, _root);

        ToolResult r = await tool.ExecuteAsync("tu",
            JsonDocument.Parse("""{ "capability": "double a number" }""").RootElement);

        Assert.True(r.IsError);                          // nothing persisted → error result → log ✗
        Assert.Contains("declined", r.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateSkillTool_HappyPath_ReturnsOkResult()
    {
        using var db = new AxonDatabase(_dbPath);
        var mgr = NewManager(db, SynthesizeOnce(SkillJson("double_number", "exit 0")), CleanSandbox(), approve: true);
        var tool = new CreateSkillTool(mgr, _root);

        ToolResult r = await tool.ExecuteAsync("tu",
            JsonDocument.Parse("""{ "capability": "double a number" }""").RootElement);

        Assert.False(r.IsError);
        Assert.Contains("double_number", r.Content);
    }
}
