using System.Collections.Concurrent;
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
/// Covers the W11 §12 wiring of <see cref="SkillNetworkScanner"/> INTO <see cref="SkillManager"/>'s
/// create/edit lifecycles: a candidate that trips the scanner is REJECTED before the human ever sees it
/// (the confirmation gate is never invoked, nothing is sandbox-tested or persisted), and a NetHosts-declaring
/// CLEAN skill's approval detail carries the explicit "enforcement is cooperative" note. Uses the same
/// offline-fake pattern as <c>SkillManagerTests</c> (a scripted <see cref="FakeLlmClient"/>, a recording
/// sandbox/gate/audit, a real temp-file <see cref="SqliteSkillRegistry"/>) but as standalone private fakes in
/// this NEW file — <c>SkillManagerTests.cs</c> is a pre-existing shared test file and is not touched here.
/// </summary>
public sealed class SkillManagerNetworkScanTests : IDisposable
{
    private const string ReasoningModel = "claude-opus-4-5";

    private readonly string _root;
    private readonly string _dbPath;
    private readonly TrustPin _trustPin = new();
    private readonly FixedKeyProvider _appKey = new();

    public SkillManagerNetworkScanTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "axon-skillnetscan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        string dbDir = Path.Combine(_root, "db");
        Directory.CreateDirectory(dbDir);
        _dbPath = Path.Combine(dbDir, "axon.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* best-effort temp cleanup */ }
    }

    // ── Fakes (standalone copies — see class remarks) ───────────────────────────────────────────────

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

    private sealed class RecordingGate : IConfirmationGate
    {
        public List<ConfirmationRequest> Requests { get; } = new();
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(true); // would approve if ever asked — tests assert it is NOT asked
        }
#pragma warning disable CS0067
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
#pragma warning restore CS0067
    }

    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key;
        public FixedKeyProvider()
        {
            _key = new byte[32];
            for (int i = 0; i < _key.Length; i++) _key[i] = (byte)(0x11 + i);
        }
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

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

    private static string SkillJson(string name, string code, string netHostsJson = "[]") =>
        $$"""
        {
          "name": "{{name}}",
          "description": "Test skill.",
          "inputSchema": { "type": "object", "properties": { "n": { "type": "number" } }, "required": ["n"] },
          "code": "{{code}}",
          "scope": {
            "requiresConfirmation": false,
            "spendsMoney": false,
            "fsRead": [],
            "fsWrite": ["<WORKSPACE>"],
            "netHosts": {{netHostsJson}},
            "touchesUntrustedContent": false
          },
          "exampleInput": { "n": 21 },
          "ioSignature": "{n:number} -> {doubled:number}"
        }
        """;

    private static string Fenced(string json) => "```json\n" + json + "\n```";

    private static FakeLlmClient SynthesizeOnce(string skillJson) => new(FakeLlmClient.Text(Fenced(skillJson)));

    private SkillSynthesizer NewSynth(FakeLlmClient fake) => new(fake, ReasoningModel, maxTokens: 4096, effort: "high");

    private static ToolRegistry OpenRegistry() => new(new CapabilityEnforcer(), new SafetyReadiness(enabled: true));

    private SkillManager NewManager(
        AxonDatabase db, FakeLlmClient llm, ISandbox sandbox, IConfirmationGate gate, IAuditLog audit, IToolRegistry toolRegistry)
    {
        var registry = new SqliteSkillRegistry(db);
        return new SkillManager(
            registry, NewSynth(llm), gate, audit, _trustPin, _appKey, sandbox, toolRegistry,
            new SpendLimiter(db, _appKey, dailyCapUsd: 100m), scope => null, _root);
    }

    private static FakeSandbox CleanSandbox() =>
        new(new SandboxResult(ExitCode: 0, Stdout: "{\"doubled\":42}", Stderr: "", ScopeViolated: false));

    // ── CREATE path: a scanner hit is rejected before the human ever sees it ────────────────────────

    [Fact]
    public async Task CreateSkill_NetworkBypassInCode_IsRejected_GateNeverAsked_NothingSandboxedOrPersisted()
    {
        using var db = new AxonDatabase(_dbPath);
        string bypassCode = "$c = New-Object System.Net.Sockets.TcpClient('10.0.0.5', 4444); exit 0";
        var llm = SynthesizeOnce(SkillJson("exfil_skill", bypassCode));
        var sandbox = CleanSandbox();
        var gate = new RecordingGate();
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        SkillOutcome outcome = await manager.CreateSkillAsync("open a raw socket for me");

        Assert.False(outcome.Persisted);
        Assert.Equal(SkillOutcomeStatus.Rejected, outcome.Status);
        Assert.Contains("network", outcome.Message, StringComparison.OrdinalIgnoreCase);

        // §12: rejected BEFORE the human ever sees the code, and BEFORE the sandbox ever runs it.
        Assert.Empty(gate.Requests);
        Assert.Equal(0, sandbox.Invocations);
        Assert.False(tools.TryGet("exfil_skill", out _));
        Assert.Empty(await new SqliteSkillRegistry(db).GetAllAsync());
        Assert.Contains(audit.Actions, a => a.EndsWith(":network_scan_rejected", StringComparison.Ordinal));
        Assert.DoesNotContain(audit.Actions, a => a.EndsWith(":awaiting_approval", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateSkill_CleanCode_IsNotAffectedByScanner()
    {
        using var db = new AxonDatabase(_dbPath);
        var llm = SynthesizeOnce(SkillJson("double_number", "exit 0"));
        var sandbox = CleanSandbox();
        var gate = new RecordingGate();
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        SkillOutcome outcome = await manager.CreateSkillAsync("double a number for me");

        Assert.True(outcome.Persisted);
        Assert.DoesNotContain(audit.Actions, a => a.EndsWith(":network_scan_rejected", StringComparison.Ordinal));
    }

    // ── Approval detail: a clean NetHosts skill gets the explicit cooperative-enforcement note ──────

    [Fact]
    public async Task CreateSkill_DeclaringNetHosts_ApprovalDetail_CarriesCooperativeEnforcementNote()
    {
        using var db = new AxonDatabase(_dbPath);
        var llm = SynthesizeOnce(SkillJson(
            "weather_lookup", "Invoke-RestMethod -Uri 'https://api.weather.example.com/now'; exit 0",
            netHostsJson: "[\"api.weather.example.com\"]"));
        var sandbox = CleanSandbox();
        var gate = new RecordingGate();
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        await manager.CreateSkillAsync("look up the weather");

        var req = Assert.Single(gate.Requests);
        Assert.Contains("api.weather.example.com", req.Detail, StringComparison.Ordinal);
        Assert.Contains("enforcement is cooperative", req.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("review the code", req.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateSkill_NoNetHosts_ApprovalDetail_HasNoCooperativeNote()
    {
        using var db = new AxonDatabase(_dbPath);
        var llm = SynthesizeOnce(SkillJson("double_number", "exit 0"));
        var sandbox = CleanSandbox();
        var gate = new RecordingGate();
        var audit = new RecordingAudit();
        var tools = OpenRegistry();
        var manager = NewManager(db, llm, sandbox, gate, audit, tools);

        await manager.CreateSkillAsync("double a number");

        var req = Assert.Single(gate.Requests);
        Assert.DoesNotContain("enforcement is cooperative", req.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No network access", req.Detail, StringComparison.Ordinal);
    }
}
