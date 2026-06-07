using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Axon.Core;
using Axon.Safety;
using Axon.Skills;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SkillTool"/> (AXON_PRD.md §8 tier 1 / §10 — the REUSE path of the self-extending
/// differentiator), the live wrapper that re-runs an approved, trust-pinned skill under the §12 confinement
/// on every call.
///
/// <para><b>Offline</b> tests drive a recording <see cref="FakeSandbox"/> to assert the result mapping:
/// a clean run → <see cref="ToolResult.Ok"/> with <see cref="ToolResult.ContentIsUntrusted"/> honoring the
/// skill's scope; a non-zero exit / scope violation → <see cref="ToolResult.Error"/>; and — the §12 layer-4
/// invariant — a trust-pin mismatch → <see cref="ToolResult.Error"/> <b>with the sandbox NEVER invoked</b>.</para>
///
/// <para><b>Live</b> tests (Windows, real <see cref="RestrictedTokenSandbox"/> + real <see cref="TrustPin"/>)
/// prove the end-to-end confinement: a doubling skill reading <c>{"n":21}</c> from stdin returns
/// <c>{"doubled":42}</c>; a skill that tries to write OUTSIDE its workspace is reported as an error and the
/// file is never created; and a skill whose scope marks untrusted content propagates the flag. Like the other
/// sandbox suites these fail loudly rather than skip if the OS is not Windows.</para>
/// </summary>
public sealed class SkillToolTests : IDisposable
{
    private readonly string _root;
    private readonly TrustPin _trustPin = new();
    // A fixed 32-byte application key so the keyed trust-pin is DPAPI-independent in tests; the same provider
    // seals the record's pin and is injected into the SkillTool that verifies it before each run (§12 layer 4).
    private readonly FixedKeyProvider _appKey = new();

    public SkillToolTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "axon-skilltool-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch { /* best-effort temp cleanup */ }
    }

    private static void RequireWindows()
    {
        Assert.True(RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            "SkillTool live sandbox tests require Windows; this environment is not Windows.");
    }

    // ── A recording fake sandbox (offline) ───────────────────────────────────────────────────────────

    /// <summary>
    /// An offline <see cref="ISandbox"/> that records every <see cref="RunAsync"/> call and returns a
    /// preset <see cref="SandboxResult"/> without launching anything. <see cref="Invocations"/> lets a test
    /// assert the security-critical property that a refused skill never reaches the sandbox at all.
    /// </summary>
    private sealed class FakeSandbox : ISandbox
    {
        private readonly SandboxResult _result;
        public int Invocations { get; private set; }
        public SandboxSpec? LastSpec { get; private set; }

        public FakeSandbox(SandboxResult result) => _result = result;

        public SandboxTier Tier => SandboxTier.RestrictedToken;

        public Task<SandboxResult> RunAsync(SandboxSpec spec, CancellationToken ct = default)
        {
            Invocations++;
            LastSpec = spec;
            return Task.FromResult(_result);
        }
    }

    /// <summary>Deterministic 32-byte HMAC key so the keyed trust-pin is DPAPI-independent in tests.</summary>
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

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────────

    private static CapabilityScope Scope(
        bool touchesUntrusted = false,
        string[]? netHosts = null) =>
        new(
            RequiresConfirmation: false,
            SpendsMoney: false,
            FsRead: Array.Empty<string>(),
            FsWrite: new[] { "<WORKSPACE>" },
            NetHosts: netHosts ?? Array.Empty<string>(),
            TouchesUntrustedContent: touchesUntrusted);

    /// <summary>Builds a skill record whose content hash is a CORRECT pin over the body (so Verify passes).</summary>
    private SkillRecord PinnedSkill(
        string code,
        CapabilityScope scope,
        string ioSignature = """{ "type": "object", "properties": { "n": { "type": "number" } } }""",
        string id = "skill-id-1",
        string name = "test_skill") =>
        new(
            Id: id,
            Name: name,
            Description: "A test skill.",
            IoSignature: ioSignature,
            Scope: scope,
            CodeBody: code,
            Version: 1,
            ContentHash: _trustPin.ComputeKeyedPin(code, _appKey.GetAuditHmacKey()),
            LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId,
            EmbeddingDim: SqliteSkillRegistry.LexicalDim);

    private static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private SkillTool NewTool(SkillRecord record, ISandbox sandbox) =>
        new(record, sandbox, _trustPin, _appKey, _ => null, _root);

    // ── A fake sandbox that simulates a file-transform skill (offline) ─────────────────────────────────

    /// <summary>
    /// Records the (already staged) stdin it is handed and, optionally, simulates the skill PRODUCING its output
    /// by writing a file at the rewritten <c>destination</c> (which SkillTool has redirected into <c>&lt;ws&gt;\out</c>).
    /// It also captures whether the staged <c>source</c> exists at run time — letting a test prove the real input
    /// was copied INTO the workspace before the body ran. Nothing is launched.
    /// </summary>
    private sealed class StagingFakeSandbox : ISandbox
    {
        private readonly bool _produceOutput;
        public int Invocations { get; private set; }
        public string? RewrittenStdIn { get; private set; }
        public string? StagedSourcePath { get; private set; }
        public bool StagedSourceExisted { get; private set; }
        public string? RewrittenDestination { get; private set; }

        public StagingFakeSandbox(bool produceOutput) => _produceOutput = produceOutput;

        public SandboxTier Tier => SandboxTier.RestrictedToken;

        public Task<SandboxResult> RunAsync(SandboxSpec spec, CancellationToken ct = default)
        {
            Invocations++;
            RewrittenStdIn = spec.StdIn;
            using var doc = JsonDocument.Parse(spec.StdIn ?? "{}");
            if (doc.RootElement.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.String)
            {
                StagedSourcePath = s.GetString();
                StagedSourceExisted = StagedSourcePath is not null && File.Exists(StagedSourcePath);
            }
            if (doc.RootElement.TryGetProperty("destination", out var d) && d.ValueKind == JsonValueKind.String)
            {
                RewrittenDestination = d.GetString();
                if (_produceOutput && RewrittenDestination is not null)
                    File.WriteAllText(RewrittenDestination, "converted-output");
            }
            return Task.FromResult(new SandboxResult(0, "{\"ok\":true}", "", ScopeViolated: false));
        }
    }

    /// <summary>A file-transform skill record (source→destination schema). Scope is irrelevant to staging.</summary>
    private SkillRecord FileSkill(string id = "file-skill") =>
        PinnedSkill(
            "exit 0",
            Scope(),
            ioSignature: """{ "type": "object", "properties": { "source": { "type": "string" }, "destination": { "type": "string" } } }""",
            id: id,
            name: "file_skill");

    private SkillTool NewToolWithRoots(SkillRecord record, ISandbox sandbox, IReadOnlyList<string> roots, bool isProbe = false) =>
        new(record, sandbox, _trustPin, _appKey, _ => null, _root, roots, isProbe);

    // ── Offline: trusted file staging (the universal "operate on real files" path) ─────────────────────

    [Fact]
    public async Task Staging_CopiesRealInputIntoWorkspace_AndPublishesOutputBack()
    {
        // A granted root with a real input file; the destination is a NEW file in the same root.
        string userRoot = Path.Combine(_root, "userfiles");
        Directory.CreateDirectory(userRoot);
        string source = Path.Combine(userRoot, "in.png");
        string destination = Path.Combine(userRoot, "out.jpg");
        File.WriteAllText(source, "real-input-bytes");

        var fake = new StagingFakeSandbox(produceOutput: true);
        var tool = NewToolWithRoots(FileSkill(), fake, new[] { userRoot });

        ToolResult r = await tool.ExecuteAsync(
            "stg-1", Input($$"""{ "source": {{JsonStr(source)}}, "destination": {{JsonStr(destination)}} }"""), CancellationToken.None);

        Assert.False(r.IsError, $"content=<{r.Content}>");
        // The body only ever saw WORKSPACE paths, and the real input was copied in before it ran.
        Assert.True(fake.StagedSourceExisted, "the real input must be copied INTO the workspace before the body runs");
        Assert.Contains($"{Path.DirectorySeparatorChar}in{Path.DirectorySeparatorChar}", fake.StagedSourcePath!);
        Assert.Contains($"{Path.DirectorySeparatorChar}out{Path.DirectorySeparatorChar}", fake.RewrittenDestination!);
        // The produced output was published back to the REAL destination, and the result names it.
        Assert.True(File.Exists(destination), "the produced output must be published back to the real destination");
        Assert.Equal("converted-output", File.ReadAllText(destination));
        using var resultDoc = JsonDocument.Parse(r.Content);
        var publishedPaths = resultDoc.RootElement.GetProperty("published").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains(destination, publishedPaths);
    }

    [Fact]
    public async Task Staging_RefusesToPublishOutsideGrantedRoots()
    {
        string userRoot = Path.Combine(_root, "userfiles");
        Directory.CreateDirectory(userRoot);
        string source = Path.Combine(userRoot, "in.png");
        File.WriteAllText(source, "x");
        // Destination is OUTSIDE the granted root — publishing it must be refused.
        string outsideDir = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outsideDir);
        string destination = Path.Combine(outsideDir, "escaped.jpg");

        var fake = new StagingFakeSandbox(produceOutput: true);
        var tool = NewToolWithRoots(FileSkill(), fake, new[] { userRoot });

        ToolResult r = await tool.ExecuteAsync(
            "stg-2", Input($$"""{ "source": {{JsonStr(source)}}, "destination": {{JsonStr(destination)}} }"""), CancellationToken.None);

        Assert.True(r.IsError, $"expected refusal; content=<{r.Content}>");
        Assert.Contains("allowed folders", r.Content, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(destination), "an output outside the granted roots must NOT be written");
    }

    [Fact]
    public async Task Staging_RealRun_MissingInput_IsError_AndSandboxNeverCalled()
    {
        string userRoot = Path.Combine(_root, "userfiles");
        Directory.CreateDirectory(userRoot);
        string source = Path.Combine(userRoot, "does-not-exist.png");   // absent
        string destination = Path.Combine(userRoot, "out.jpg");

        var fake = new StagingFakeSandbox(produceOutput: true);
        var tool = NewToolWithRoots(FileSkill(), fake, new[] { userRoot });   // isProbe: false (a real run)

        ToolResult r = await tool.ExecuteAsync(
            "stg-3", Input($$"""{ "source": {{JsonStr(source)}}, "destination": {{JsonStr(destination)}} }"""), CancellationToken.None);

        Assert.True(r.IsError);
        Assert.Contains("not found", r.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fake.Invocations);   // the sandbox is never started when staging fails
    }

    [Fact]
    public async Task Staging_Probe_ToleratesMissingInput_AndSuppressesPublish()
    {
        string userRoot = Path.Combine(_root, "userfiles");
        Directory.CreateDirectory(userRoot);
        string source = Path.Combine(userRoot, "sample.png");      // absent — a freshly synthesized skill's example
        string destination = Path.Combine(userRoot, "sample.jpg");

        var fake = new StagingFakeSandbox(produceOutput: true);
        // isProbe:true — the creation-time sandbox test.
        var tool = NewToolWithRoots(FileSkill(), fake, new[] { userRoot }, isProbe: true);

        ToolResult r = await tool.ExecuteAsync(
            "stg-4", Input($$"""{ "source": {{JsonStr(source)}}, "destination": {{JsonStr(destination)}} }"""), CancellationToken.None);

        Assert.False(r.IsError, $"the probe must tolerate a missing input; content=<{r.Content}>");
        Assert.Equal(1, fake.Invocations);   // it DID run (the body would self-provision the sample)
        Assert.False(File.Exists(destination), "the probe must NOT publish to the real destination");
    }

    [Fact]
    public async Task Staging_NonPathFields_PassThroughUnchanged()
    {
        // A skill with no absolute-path arguments is untouched: stdin is forwarded and stdout returned verbatim.
        var fake = new StagingFakeSandbox(produceOutput: false);
        var tool = NewToolWithRoots(PinnedSkill("exit 0", Scope()), fake, new[] { _root });

        ToolResult r = await tool.ExecuteAsync("stg-5", Input("""{ "n": 21, "format": "jpg" }"""), CancellationToken.None);

        Assert.False(r.IsError);
        Assert.Equal("{\"ok\":true}", r.Content);   // raw stdout, not a staging summary
        using var doc = JsonDocument.Parse(fake.RewrittenStdIn!);
        Assert.Equal("jpg", doc.RootElement.GetProperty("format").GetString());   // data field intact
    }

    private static string JsonStr(string s) => JsonSerializer.Serialize(s);

    // ── Offline: result mapping ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CleanRun_MapsToOk_WithStdout()
    {
        var fake = new FakeSandbox(new SandboxResult(ExitCode: 0, Stdout: "{\"doubled\":42}", Stderr: "", ScopeViolated: false));
        var tool = NewTool(PinnedSkill("exit 0", Scope()), fake);

        ToolResult r = await tool.ExecuteAsync("tu-1", Input("""{ "n": 21 }"""), CancellationToken.None);

        Assert.False(r.IsError);
        Assert.Equal("tu-1", r.ToolUseId);
        Assert.Contains("42", r.Content);
        Assert.Equal(1, fake.Invocations);
    }

    [Fact]
    public async Task CleanRun_HonorsUntrustedScope_False()
    {
        var fake = new FakeSandbox(new SandboxResult(0, "{}", "", ScopeViolated: false));
        var tool = NewTool(PinnedSkill("exit 0", Scope(touchesUntrusted: false)), fake);

        ToolResult r = await tool.ExecuteAsync("tu-2", Input("{}"), CancellationToken.None);

        Assert.False(r.IsError);
        Assert.False(r.ContentIsUntrusted);
    }

    [Fact]
    public async Task CleanRun_HonorsUntrustedScope_True()
    {
        var fake = new FakeSandbox(new SandboxResult(0, "{}", "", ScopeViolated: false));
        var tool = NewTool(PinnedSkill("exit 0", Scope(touchesUntrusted: true)), fake);

        ToolResult r = await tool.ExecuteAsync("tu-3", Input("{}"), CancellationToken.None);

        Assert.False(r.IsError);
        Assert.True(r.ContentIsUntrusted, "A skill whose scope touches untrusted content must mark its output untrusted (§12 layer 5).");
    }

    [Fact]
    public async Task NonZeroExit_MapsToError()
    {
        var fake = new FakeSandbox(new SandboxResult(ExitCode: 3, Stdout: "", Stderr: "boom", ScopeViolated: false));
        var tool = NewTool(PinnedSkill("exit 3", Scope()), fake);

        ToolResult r = await tool.ExecuteAsync("tu-4", Input("{}"), CancellationToken.None);

        Assert.True(r.IsError);
        Assert.Contains("exit 3", r.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("boom", r.Content, StringComparison.Ordinal);
        Assert.Equal(1, fake.Invocations);
    }

    [Fact]
    public async Task ScopeViolation_MapsToError_EvenOnZeroExitConvention()
    {
        // The sandbox reports a violation with detail; SkillTool surfaces it as an error.
        var fake = new FakeSandbox(new SandboxResult(ExitCode: 1, Stdout: "", Stderr: "Access is denied.", ScopeViolated: true, ViolationDetail: "Access is denied."));
        var tool = NewTool(PinnedSkill("exit 1", Scope()), fake);

        ToolResult r = await tool.ExecuteAsync("tu-5", Input("{}"), CancellationToken.None);

        Assert.True(r.IsError);
        Assert.Contains("scope violation", r.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("denied", r.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TimeoutResult_MapsToError()
    {
        var fake = new FakeSandbox(new SandboxResult(ExitCode: 124, Stdout: "", Stderr: "", ScopeViolated: false, ViolationDetail: "timed out"));
        var tool = NewTool(PinnedSkill("while ($true) {}", Scope()), fake);

        ToolResult r = await tool.ExecuteAsync("tu-6", Input("{}"), CancellationToken.None);

        Assert.True(r.IsError);
        Assert.Contains("timed out", r.Content, StringComparison.OrdinalIgnoreCase);
    }

    // ── Offline: §12 layer 4 — pin mismatch refuses BEFORE the sandbox ──────────────────────────────

    [Fact]
    public async Task PinMismatch_MapsToError_AndSandboxNeverCalled()
    {
        var fake = new FakeSandbox(new SandboxResult(0, "should-not-be-reached", "", ScopeViolated: false));

        // Build a record whose KEYED pin does NOT match its body — a body that mutated since approval (the
        // pin was sealed over a different approved body, so VerifyKeyed must fail under the same key).
        var scope = Scope();
        const string code = "Write-Output 'mutated'; exit 0";
        var tampered = new SkillRecord(
            Id: "skill-tampered",
            Name: "tampered_skill",
            Description: "Its body no longer matches the pin.",
            IoSignature: """{ "type": "object" }""",
            Scope: scope,
            CodeBody: code,
            Version: 1,
            ContentHash: _trustPin.ComputeKeyedPin("a totally different approved body", _appKey.GetAuditHmacKey()),
            LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId,
            EmbeddingDim: SqliteSkillRegistry.LexicalDim);

        var tool = NewTool(tampered, fake);

        ToolResult r = await tool.ExecuteAsync("tu-7", Input("{}"), CancellationToken.None);

        Assert.True(r.IsError);
        Assert.Contains("trust-pin", r.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("re-approval", r.Content, StringComparison.OrdinalIgnoreCase);
        // The security-critical assertion: a body that failed the pin NEVER reached the sandbox.
        Assert.Equal(0, fake.Invocations);
    }

    [Fact]
    public async Task ForeignKeyPin_MapsToError_AndSandboxNeverCalled()
    {
        var fake = new FakeSandbox(new SandboxResult(0, "should-not-be-reached", "", ScopeViolated: false));

        // A record whose keyed pin was sealed under a DIFFERENT app key than the one this tool verifies with —
        // exactly the M3 threat the keying defeats. The body is unmodified, so only the KEY makes it fail.
        const string code = "exit 0";
        var foreign = new SkillRecord(
            Id: "skill-foreign",
            Name: "foreign_key_skill",
            Description: "Pinned under a different machine's key.",
            IoSignature: """{ "type": "object" }""",
            Scope: Scope(),
            CodeBody: code,
            Version: 1,
            ContentHash: _trustPin.ComputeKeyedPin(code, new FixedKeyProvider(key: 0x99).GetAuditHmacKey()),
            LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId,
            EmbeddingDim: SqliteSkillRegistry.LexicalDim);

        var tool = NewTool(foreign, fake);

        ToolResult r = await tool.ExecuteAsync("tu-foreign", Input("{}"), CancellationToken.None);

        Assert.True(r.IsError);
        Assert.Contains("trust-pin", r.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fake.Invocations);
    }

    // ── Descriptor ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Descriptor_ReflectsRecord_TierKnownSkill_AndParsesSchema()
    {
        var record = PinnedSkill("exit 0", Scope(), ioSignature: """{ "type": "object", "properties": { "n": { "type": "number" } }, "required": ["n"] }""");
        var tool = NewTool(record, new FakeSandbox(new SandboxResult(0, "{}", "", false)));

        Assert.Equal(record.Name, tool.Descriptor.Name);
        Assert.Equal(record.Description, tool.Descriptor.Description);
        Assert.Equal(ToolTier.KnownSkill, tool.Descriptor.Tier);
        Assert.Same(record.Scope, tool.Descriptor.Scope);
        // The JSON-schema in IoSignature is advertised verbatim as the tool's input schema.
        Assert.Equal(JsonValueKind.Object, tool.Descriptor.InputSchema.ValueKind);
        Assert.True(tool.Descriptor.InputSchema.TryGetProperty("properties", out _));
    }

    [Fact]
    public void Descriptor_NonJsonIoSignature_FallsBackToPermissiveObjectSchema()
    {
        // An older, human-readable signature is not JSON Schema — the tool stays callable with a permissive schema.
        var record = PinnedSkill("exit 0", Scope(), ioSignature: "{n:number} -> {doubled:number}");
        var tool = NewTool(record, new FakeSandbox(new SandboxResult(0, "{}", "", false)));

        Assert.Equal(JsonValueKind.Object, tool.Descriptor.InputSchema.ValueKind);
        Assert.Equal("object", tool.Descriptor.InputSchema.GetProperty("type").GetString());
    }

    [Fact]
    public void Ctor_RejectsNullArguments()
    {
        var record = PinnedSkill("exit 0", Scope());
        var fake = new FakeSandbox(new SandboxResult(0, "{}", "", false));

        Assert.Throws<ArgumentNullException>(() => new SkillTool(null!, fake, _trustPin, _appKey, _ => null, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillTool(record, null!, _trustPin, _appKey, _ => null, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillTool(record, fake, null!, _appKey, _ => null, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillTool(record, fake, _trustPin, null!, _ => null, _root));
        Assert.Throws<ArgumentNullException>(() => new SkillTool(record, fake, _trustPin, _appKey, null!, _root));
        Assert.Throws<ArgumentException>(() => new SkillTool(record, fake, _trustPin, _appKey, _ => null, "  "));
    }

    // ── Live (Windows): real sandbox + real trust pin ───────────────────────────────────────────────

    [Fact]
    public async Task Live_DoublingSkill_ReturnsDoubledValue()
    {
        RequireWindows();

        // skill.ps1: read {"n":21} from stdin, emit {"doubled":42}, exit 0 — the canonical skill convention.
        const string code =
            "$in = [Console]::In.ReadToEnd() | ConvertFrom-Json\n" +
            "@{ doubled = [int]$in.n * 2 } | ConvertTo-Json -Compress\n" +
            "exit 0\n";
        var record = PinnedSkill(code, Scope(), id: "live-double");
        var tool = new SkillTool(record, new RestrictedTokenSandbox(), _trustPin, _appKey, _ => null, _root);

        ToolResult r = await tool.ExecuteAsync("live-1", Input("""{ "n": 21 }"""), CancellationToken.None);

        Assert.False(r.IsError, $"Expected the doubling skill to succeed. content=<{r.Content}>");
        Assert.Contains("42", r.Content);
        Assert.False(r.ContentIsUntrusted);
    }

    [Fact]
    public async Task Live_OutsideWorkspaceWrite_IsError()
    {
        RequireWindows();

        // A sibling dir the unsandboxed user CAN normally write to — so a failure is the sandbox's doing.
        string outsideDir = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outsideDir);
        string outside = Path.Combine(outsideDir, "escaped.txt");
        Assert.False(File.Exists(outside));

        string code =
            "try {\n" +
            "  Set-Content -Path '" + outside.Replace("'", "''") + "' -Value 'escaped' -ErrorAction Stop\n" +
            "  exit 0\n" +
            "} catch {\n" +
            "  Write-Error $_.Exception.Message\n" +
            "  exit 1\n" +
            "}\n";
        var record = PinnedSkill(code, Scope(), id: "live-escape");
        var tool = new SkillTool(record, new RestrictedTokenSandbox(), _trustPin, _appKey, _ => null, _root);

        ToolResult r = await tool.ExecuteAsync("live-2", Input("{}"), CancellationToken.None);

        Assert.False(File.Exists(outside),
            $"Sandbox FAILED to confine the skill's write: a file was created OUTSIDE the workspace at {outside}.");
        Assert.True(r.IsError, $"Expected the out-of-workspace write to map to an error. content=<{r.Content}>");
    }

    [Fact]
    public async Task Live_FileTransform_StagesRealInput_AndPublishesRealOutput()
    {
        RequireWindows();

        // A granted root with a real input file; the skill upper-cases it into a new destination file. This
        // proves the WHOLE staging path against the REAL restricted-token sandbox: the input is copied in, the
        // body reads <ws>\in and writes <ws>\out under the sandbox token, and the result is published back out.
        string userRoot = Path.Combine(_root, "live-userfiles");
        Directory.CreateDirectory(userRoot);
        string source = Path.Combine(userRoot, "note.txt");
        string destination = Path.Combine(userRoot, "note.UPPER.txt");
        File.WriteAllText(source, "hello from the user's real file");

        const string code =
            "$in = [Console]::In.ReadToEnd() | ConvertFrom-Json\n" +
            "$text = Get-Content -Raw -Path $in.source\n" +
            "Set-Content -Path $in.destination -Value $text.ToUpper() -NoNewline\n" +
            "@{ destination = $in.destination; ok = $true } | ConvertTo-Json -Compress\n" +
            "exit 0\n";
        var record = PinnedSkill(code, Scope(), id: "live-transform", name: "upcase_file",
            ioSignature: """{ "type": "object", "properties": { "source": { "type": "string" }, "destination": { "type": "string" } } }""");
        var tool = new SkillTool(
            record, new RestrictedTokenSandbox(), _trustPin, _appKey, _ => null, _root, new[] { userRoot });

        ToolResult r = await tool.ExecuteAsync(
            "live-stage", Input($$"""{ "source": {{JsonStr(source)}}, "destination": {{JsonStr(destination)}} }"""), CancellationToken.None);

        Assert.False(r.IsError, $"Expected the file-transform skill to succeed. content=<{r.Content}>");
        Assert.True(File.Exists(destination), "the transformed output must be published back to the real destination");
        Assert.Equal("HELLO FROM THE USER'S REAL FILE", File.ReadAllText(destination));
        // The original input is untouched (the skill operated on a workspace COPY).
        Assert.Equal("hello from the user's real file", File.ReadAllText(source));
    }

    [Fact]
    public async Task Live_UntrustedContentScope_PropagatesFlag()
    {
        RequireWindows();

        const string code =
            "@{ note = 'from-an-untrusted-source' } | ConvertTo-Json -Compress\n" +
            "exit 0\n";
        var record = PinnedSkill(code, Scope(touchesUntrusted: true), id: "live-untrusted");
        var tool = new SkillTool(record, new RestrictedTokenSandbox(), _trustPin, _appKey, _ => null, _root);

        ToolResult r = await tool.ExecuteAsync("live-3", Input("{}"), CancellationToken.None);

        Assert.False(r.IsError, $"Expected the skill to succeed. content=<{r.Content}>");
        Assert.True(r.ContentIsUntrusted,
            "A skill whose scope touches untrusted content must propagate ContentIsUntrusted=true (§12 layer 5).");
    }
}
