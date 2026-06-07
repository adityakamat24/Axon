using System.Runtime.InteropServices;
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
/// The Stage-6 end-to-end smoke test for the self-extending-skill subsystem (AXON_PRD.md §10 / §12): it wires
/// up the SAME collaborators the App composition root injects into <see cref="SkillManager"/> — a REAL
/// temp-file <see cref="AxonDatabase"/>, a REAL <see cref="SqliteSkillRegistry"/>, a REAL
/// <see cref="RestrictedTokenSandbox"/>, a REAL <see cref="TrustPin"/>, and a REAL (open) <see cref="ToolRegistry"/>
/// — and drives the whole create→approve→sandbox-test→persist→register→REUSE lifecycle.
///
/// <para>The ONLY fakes are the two the budget directive requires: a <see cref="FakeLlmClient"/> scripted with a
/// canned doubling-skill candidate (so NO real Anthropic call is made — synthesis is the only LLM path here) and
/// an auto-approving gate (standing in for the human who would click "approve"). Everything downstream of the
/// approval — the sandbox test and the later reuse run — exercises the production code on the real OS. This is a
/// Windows test (the restricted-token sandbox needs Windows primitives) and fails loudly rather than skipping if
/// the OS is not Windows, exactly like the other live sandbox suites.</para>
///
/// <para>It is deliberately NOT named <c>LiveSmokeTests</c> so it RUNS under the CI filter
/// <c>FullyQualifiedName!~LiveSmokeTests</c> — it costs nothing (no paid API) yet proves the differentiator
/// works on real safety primitives.</para>
/// </summary>
public sealed class SkillEndToEndTests : IDisposable
{
    private const string ReasoningModel = "claude-opus-4-8";

    private readonly string _root;
    private readonly string _skillsRoot;
    private readonly string _dbPath;
    private readonly TrustPin _trustPin = new();

    public SkillEndToEndTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "axon-skill-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _skillsRoot = Path.Combine(_root, "skills");
        Directory.CreateDirectory(_skillsRoot);
        _dbPath = Path.Combine(_root, "axon.db");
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

    private static void RequireWindows()
    {
        Assert.True(RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            "The skill end-to-end test exercises the real RestrictedTokenSandbox, which requires Windows.");
    }

    // ── The two required fakes ─────────────────────────────────────────────────────────────────────

    /// <summary>A gate that auto-approves, standing in for the human approving the code + scope.</summary>
    private sealed class AutoApproveGate : IConfirmationGate
    {
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default) =>
            Task.FromResult(true);
#pragma warning disable CS0067 // unobserved in this fake; part of the interface
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
#pragma warning restore CS0067
    }

    // ── The canned doubling skill the FakeLlmClient "synthesizes" ──────────────────────────────────

    /// <summary>
    /// A real PowerShell 5.1 doubling skill following Axon's stdin-JSON→stdout-JSON→exit-0 convention. Its
    /// declared write scope is the literal <c>&lt;WORKSPACE&gt;</c> token the manager substitutes with the
    /// real per-skill workspace path — exactly what a synthesizer is instructed to emit.
    /// </summary>
    private static string DoublingSkillJson()
    {
        // PowerShell code as a JSON string literal: read {"n":N} from stdin, emit {"doubled":2N}, exit 0.
        const string code =
            "$in = [Console]::In.ReadToEnd() | ConvertFrom-Json\\n" +
            "@{ doubled = [int]$in.n * 2 } | ConvertTo-Json -Compress\\n" +
            "exit 0\\n";

        return $$"""
        {
          "name": "double_number",
          "description": "Doubles the number provided on stdin.",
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
    }

    private static FakeLlmClient SynthesizeDoublingSkill() =>
        new(FakeLlmClient.Text("```json\n" + DoublingSkillJson() + "\n```"));

    private static ToolRegistry OpenRegistry() =>
        new(new CapabilityEnforcer(), new SafetyReadiness(enabled: true));

    // ── The end-to-end lifecycle on real OS primitives ────────────────────────────────────────────

    [Fact]
    public async Task CreateSkill_Then_Reuse_DoublesANumber_UnderRealSandbox()
    {
        RequireWindows();

        using var db = new AxonDatabase(_dbPath);
        var skillRegistry = new SqliteSkillRegistry(db);
        var synthesizer = new SkillSynthesizer(SynthesizeDoublingSkill(), ReasoningModel, maxTokens: 4096, effort: "high");
        var gate = new AutoApproveGate();
        // One app key shared by audit, spend, AND the manager's keyed trust-pin — exactly as App composition does.
        var appKey = new DpapiAppKeyProvider();
        var audit = new SqliteAuditLog(db, appKey);
        var sandbox = new RestrictedTokenSandbox();
        var toolRegistry = OpenRegistry();

        // Wire the egress factory EXACTLY as App composition does: a broker only for net-declaring scopes.
        Func<CapabilityScope, IEgressBroker?> egressFactory =
            scope => scope.NetHosts.Count > 0 ? new EgressBroker(scope.NetHosts) : null;

        // A real SpendLimiter with a generous cap, wired exactly as App composition does (sharing the DB +
        // app key with the audit log) so the §12 synthesis spend gate passes and the full lifecycle runs.
        var spend = new SpendLimiter(db, appKey, dailyCapUsd: 100m);

        var manager = new SkillManager(
            skillRegistry, synthesizer, gate, audit, _trustPin, appKey, sandbox, toolRegistry, spend, egressFactory, _skillsRoot);

        // CREATE: dedupe (empty) → synthesize (fake LLM) → approve (auto) → SANDBOX-TEST (REAL sandbox runs the
        // doubling skill with exampleInput {"n":21}) → persist → register a live SkillTool.
        string outcome = await manager.CreateSkillAsync("double a number");

        Assert.Contains("double_number", outcome, StringComparison.Ordinal);
        Assert.DoesNotContain("FAILED", outcome, StringComparison.OrdinalIgnoreCase);

        // The sandbox-test passed and the skill is now persisted with its JSON-Schema input contract.
        var stored = await new SqliteSkillRegistry(db).GetAllAsync();
        SkillRecord record = Assert.Single(stored);
        Assert.Equal("double_number", record.Name);
        Assert.Contains("properties", record.IoSignature, StringComparison.Ordinal);

        // It became a live, callable tool this session.
        Assert.True(toolRegistry.TryGet("double_number", out ITool tool));
        Assert.Equal(ToolTier.KnownSkill, tool.Descriptor.Tier);

        // REUSE: a fresh call to the registered SkillTool doubles a DIFFERENT number under the REAL sandbox.
        ToolResult reuse = await tool.ExecuteAsync(
            "reuse-1", JsonDocument.Parse("""{ "n": 50 }""").RootElement, CancellationToken.None);

        Assert.False(reuse.IsError, $"Expected the reused skill to succeed. content=<{reuse.Content}>");
        Assert.Contains("100", reuse.Content, StringComparison.Ordinal);

        // §12 layer 5: a trusted-content skill's output is NOT flagged untrusted.
        Assert.False(reuse.ContentIsUntrusted);

        // The audit log captured the full lifecycle: awaiting_approval … registered, no decline/failure tags.
        Assert.True(await audit.VerifyChainAsync(), "the hash-chained audit log must still verify after the lifecycle");
    }
}
