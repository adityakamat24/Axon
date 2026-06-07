using Axon.Core;
using Axon.Skills;
using Axon.Tests.Fakes;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SkillSynthesizer"/> (AXON_PRD.md §10.2 — the self-extending differentiator), the Opus
/// structured-output step that turns a capability request into a parsed <see cref="SkillCandidate"/>.
///
/// <para><b>Output contract (post field-hardening).</b> The model replies with TWO fenced blocks: a
/// <c>```json</c> METADATA object (name/description/inputSchema/scope/exampleInput/ioSignature, NO code) and
/// a separate <c>```powershell</c> block with the raw script — so the model never has to JSON-escape a
/// multi-line script (the cause of the malformed-JSON synthesis failures seen in the field). Scope's
/// fsRead/fsWrite/netHosts arrays are parsed leniently (a stray boolean → least-privilege empty).</para>
///
/// <para>The §12 contract mirrors <c>UntrustedReader</c>: synthesis carries an EMPTY tools array and
/// <see cref="ToolChoice.None"/>, so it can only DESCRIBE a skill, never run one. Parsing is total — a
/// malformed/missing/illegal reply yields a failure result, never an exception. All assertions are offline
/// against <see cref="FakeLlmClient"/>.</para>
/// </summary>
public sealed class SkillSynthesizerTests
{
    private const string ReasoningModel = "claude-opus-4-5";

    /// <summary>Well-formed skill METADATA (no code — code lives in the separate ```powershell block).</summary>
    private const string WellFormedJson = """
        {
          "name": "double_number",
          "description": "Doubles the number provided on stdin.",
          "inputSchema": { "type": "object", "properties": { "n": { "type": "number" } }, "required": ["n"] },
          "scope": {
            "requiresConfirmation": false,
            "spendsMoney": false,
            "fsRead": [],
            "fsWrite": [],
            "netHosts": [],
            "touchesUntrustedContent": false
          },
          "exampleInput": { "n": 21 },
          "ioSignature": "{n:number} -> {doubled:number}"
        }
        """;

    private const string WellFormedCode = """
        $in = [Console]::In.ReadToEnd() | ConvertFrom-Json
        @{ doubled = $in.n * 2 } | ConvertTo-Json
        exit 0
        """;

    /// <summary>The full two-block reply: a ```json metadata block + a ```powershell code block.</summary>
    private static string Reply(string json, string code) =>
        "```json\n" + json + "\n```\n```powershell\n" + code + "\n```";

    /// <summary>A ```json-only reply (no code block) — used to exercise metadata/no-code failure paths.</summary>
    private static string Fenced(string json) => "```json\n" + json + "\n```";

    private static SkillSynthesizer NewSynthesizer(FakeLlmClient fake) =>
        new(fake, ReasoningModel, maxTokens: 4096, effort: "high");

    // ── Happy path ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task TwoBlocks_YieldCandidate_WithAllFields_AndCodeFromPowerShellBlock()
    {
        var fake = new FakeLlmClient(FakeLlmClient.Text(Reply(WellFormedJson, WellFormedCode)));
        var synth = NewSynthesizer(fake);

        var result = await synth.SynthesizeAsync("double a number for me");

        Assert.True(result.Success);
        Assert.Null(result.Error);
        var c = result.Candidate!;
        Assert.Equal("double_number", c.Name);
        Assert.Equal("Doubles the number provided on stdin.", c.Description);
        Assert.Equal("{n:number} -> {doubled:number}", c.IoSignature);
        // Code came from the ```powershell block.
        Assert.Contains("ConvertFrom-Json", c.Code, StringComparison.Ordinal);
        Assert.Contains("ConvertTo-Json", c.Code, StringComparison.Ordinal);
        Assert.Contains("exit 0", c.Code, StringComparison.Ordinal);

        using var schema = System.Text.Json.JsonDocument.Parse(c.InputSchemaJson);
        Assert.Equal(System.Text.Json.JsonValueKind.Object, schema.RootElement.ValueKind);
        using var example = System.Text.Json.JsonDocument.Parse(c.ExampleInputJson);
        Assert.Equal(21, example.RootElement.GetProperty("n").GetInt32());

        Assert.False(c.Scope.RequiresConfirmation);
        Assert.False(c.Scope.SpendsMoney);
        Assert.False(c.Scope.TouchesUntrustedContent);
        Assert.Empty(c.Scope.FsRead);
        Assert.Empty(c.Scope.FsWrite);
        Assert.Empty(c.Scope.NetHosts);
    }

    [Fact]
    public async Task ProseWrappedBlocks_AreStillParsed()
    {
        string reply =
            "Sure! Here's a skill that doubles a number.\n\n" +
            Reply(WellFormedJson, WellFormedCode) +
            "\n\nLet me know if you'd like any changes.";
        var fake = new FakeLlmClient(FakeLlmClient.Text(reply));
        var synth = NewSynthesizer(fake);

        var result = await synth.SynthesizeAsync("double a number");

        Assert.True(result.Success);
        Assert.Equal("double_number", result.Candidate!.Name);
        Assert.Contains("exit 0", result.Candidate.Code, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonDefaultScope_IsParsed()
    {
        const string json = """
            {
              "name": "fetch_quote",
              "description": "Fetches a stock quote over HTTPS.",
              "inputSchema": { "type": "object", "properties": { "symbol": { "type": "string" } } },
              "scope": {
                "requiresConfirmation": true,
                "spendsMoney": false,
                "fsRead": [],
                "fsWrite": ["<WORKSPACE>"],
                "netHosts": ["api.example.com"],
                "touchesUntrustedContent": true
              },
              "exampleInput": { "symbol": "ACME" },
              "ioSignature": "{symbol:string} -> {price:number}"
            }
            """;
        var fake = new FakeLlmClient(FakeLlmClient.Text(Reply(json, "exit 0")));
        var synth = NewSynthesizer(fake);

        var result = await synth.SynthesizeAsync("get me a stock quote");

        Assert.True(result.Success);
        var scope = result.Candidate!.Scope;
        Assert.True(scope.RequiresConfirmation);
        Assert.True(scope.TouchesUntrustedContent);
        Assert.Equal(new[] { "<WORKSPACE>" }, scope.FsWrite);
        Assert.Equal(new[] { "api.example.com" }, scope.NetHosts);
    }

    [Fact]
    public async Task BooleanScopeArrays_AreCoercedToEmpty_NotRejected()
    {
        // The dominant field failure: real models sometimes answer fsRead/fsWrite/netHosts as booleans
        // ("does it read files?" → true) instead of path lists. We coerce to least-privilege empty rather
        // than rejecting the whole skill (the sandbox confines writes to the workspace regardless).
        const string json = """
            {
              "name": "lenient_scope",
              "description": "Scope arrays given as booleans.",
              "inputSchema": { "type": "object", "properties": { "value": { "type": "number" } } },
              "scope": { "requiresConfirmation": false, "spendsMoney": false, "fsRead": true, "fsWrite": false, "netHosts": false, "touchesUntrustedContent": false },
              "exampleInput": { "value": 1 },
              "ioSignature": "{value:number} -> {}"
            }
            """;
        var fake = new FakeLlmClient(FakeLlmClient.Text(Reply(json, "exit 0")));
        var synth = NewSynthesizer(fake);

        var result = await synth.SynthesizeAsync("lenient scope");

        Assert.True(result.Success);
        Assert.Empty(result.Candidate!.Scope.FsRead);
        Assert.Empty(result.Candidate.Scope.FsWrite);
        Assert.Empty(result.Candidate.Scope.NetHosts);
    }

    // ── Failure paths (never throw — return an error result) ─────────────────────

    [Fact]
    public async Task MalformedJson_ReturnsError_DoesNotThrow()
    {
        var fake = new FakeLlmClient(FakeLlmClient.Text(Fenced("{ \"name\": \"oops\", ")));
        var synth = NewSynthesizer(fake);

        var result = await synth.SynthesizeAsync("do something");

        Assert.False(result.Success);
        Assert.Null(result.Candidate);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public async Task NoCodeBlock_ReturnsError()
    {
        // Valid metadata, but the reply has NO ```powershell block (and no embedded code field).
        var fake = new FakeLlmClient(FakeLlmClient.Text(Fenced(WellFormedJson)));
        var synth = NewSynthesizer(fake);

        var result = await synth.SynthesizeAsync("missing code");

        Assert.False(result.Success);
        Assert.Contains("code", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EmbeddedCodeField_IsUsed_WhenNoPowerShellBlock()
    {
        // Back-compat: an older single-block reply that embeds "code" in the JSON still works.
        const string json = """
            {
              "name": "legacy_code",
              "description": "Code embedded in JSON.",
              "inputSchema": { "type": "object", "properties": { "n": { "type": "number" } } },
              "code": "exit 0",
              "scope": { "requiresConfirmation": false, "spendsMoney": false, "fsRead": [], "fsWrite": [], "netHosts": [], "touchesUntrustedContent": false },
              "exampleInput": { "n": 1 },
              "ioSignature": "{n:number} -> {}"
            }
            """;
        var fake = new FakeLlmClient(FakeLlmClient.Text(Fenced(json)));
        var synth = NewSynthesizer(fake);

        var result = await synth.SynthesizeAsync("legacy");

        Assert.True(result.Success);
        Assert.Equal("exit 0", result.Candidate!.Code);
    }

    [Theory]
    [InlineData("Double_Number")]  // uppercase
    [InlineData("2double")]        // leading digit
    [InlineData("ab")]             // too short (needs >= 3)
    [InlineData("has spaces")]     // illegal char
    public async Task IllegalName_ReturnsError(string badName)
    {
        string json = WellFormedJson.Replace("\"double_number\"", "\"" + badName + "\"", StringComparison.Ordinal);
        var fake = new FakeLlmClient(FakeLlmClient.Text(Reply(json, WellFormedCode)));
        var synth = NewSynthesizer(fake);

        var result = await synth.SynthesizeAsync("name check");

        Assert.False(result.Success);
        Assert.Contains("name", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReservedPathFieldName_InSchema_ReturnsError()
    {
        const string json = """
            {
              "name": "read_thing",
              "description": "Reads a thing.",
              "inputSchema": { "type": "object", "properties": { "path": { "type": "string" } } },
              "scope": { "requiresConfirmation": false, "spendsMoney": false, "fsRead": [], "fsWrite": [], "netHosts": [], "touchesUntrustedContent": false },
              "exampleInput": { "path": "x" },
              "ioSignature": "{path:string} -> {}"
            }
            """;
        var fake = new FakeLlmClient(FakeLlmClient.Text(Reply(json, "exit 0")));
        var synth = NewSynthesizer(fake);

        var result = await synth.SynthesizeAsync("read a thing");

        Assert.False(result.Success);
        Assert.Contains("reserved", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReservedPathFieldName_NewlyAddedEnforcerName_IsRejected()
    {
        // Regression guard for the drift fix: 'src'/'dest'/'savepath' are confined by the CapabilityEnforcer
        // and must now be rejected by the synthesizer too (they were previously missing from the list).
        foreach (string reserved in new[] { "src", "dest", "savepath", "filepath", "writepath" })
        {
            string json = $$"""
                {
                  "name": "uses_reserved",
                  "description": "Uses a reserved field.",
                  "inputSchema": { "type": "object", "properties": { "{{reserved}}": { "type": "string" } } },
                  "scope": { "requiresConfirmation": false, "spendsMoney": false, "fsRead": [], "fsWrite": [], "netHosts": [], "touchesUntrustedContent": false },
                  "exampleInput": { "{{reserved}}": "x" },
                  "ioSignature": "x -> y"
                }
                """;
            var fake = new FakeLlmClient(FakeLlmClient.Text(Reply(json, "exit 0")));
            var result = await NewSynthesizer(fake).SynthesizeAsync("x");
            Assert.False(result.Success, $"'{reserved}' should be rejected as a reserved path field-name");
            Assert.Contains("reserved", result.Error!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task NoJsonAtAll_ReturnsError()
    {
        var fake = new FakeLlmClient(FakeLlmClient.Text("I'm sorry, I can't build that skill."));
        var synth = NewSynthesizer(fake);

        var result = await synth.SynthesizeAsync("impossible thing");

        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public async Task NonObjectInputSchema_ReturnsError()
    {
        const string json = """
            {
              "name": "bad_schema",
              "description": "Has a non-object schema.",
              "inputSchema": "not an object",
              "scope": { "requiresConfirmation": false, "spendsMoney": false, "fsRead": [], "fsWrite": [], "netHosts": [], "touchesUntrustedContent": false },
              "exampleInput": { "n": 1 },
              "ioSignature": "{} -> {}"
            }
            """;
        var fake = new FakeLlmClient(FakeLlmClient.Text(Reply(json, "exit 0")));
        var synth = NewSynthesizer(fake);

        var result = await synth.SynthesizeAsync("bad schema");

        Assert.False(result.Success);
        Assert.Contains("inputSchema", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    // ── Request shape (the §12 / structured-output contract) ─────────────────────

    [Fact]
    public async Task Request_IsToolLess_OnReasoningModel_WithEffort()
    {
        var fake = new FakeLlmClient(FakeLlmClient.Text(Reply(WellFormedJson, WellFormedCode)));
        var synth = NewSynthesizer(fake);

        await synth.SynthesizeAsync("double a number");

        var request = Assert.Single(fake.ReceivedRequests);
        Assert.Empty(request.Tools);
        Assert.Equal(ToolChoiceMode.None, request.ToolChoice.Mode);
        Assert.Null(request.ToolChoice.ToolName);
        Assert.Equal(ReasoningModel, request.Model);
        Assert.Equal("high", request.Effort);
        Assert.Equal(ThinkingMode.Off, request.Thinking);
        Assert.Equal(4096, request.MaxTokens);

        var userTurn = Assert.Single(request.Messages);
        Assert.Equal("user", userTurn.Role);
        var block = Assert.IsType<TurnText>(Assert.Single(userTurn.Blocks));
        Assert.Equal("double a number", block.Text);
    }

    [Fact]
    public void SystemPrompt_LocksTheIoConventionAndTwoBlockContract()
    {
        string prompt = SkillSynthesizer.BuildSystemPrompt();

        // I/O convention: stdin JSON in, stdout JSON out, exit 0 = success.
        Assert.Contains("stdin", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ConvertFrom-Json", prompt, StringComparison.Ordinal);
        Assert.Contains("stdout", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ConvertTo-Json", prompt, StringComparison.Ordinal);
        Assert.Contains("exit 0", prompt, StringComparison.Ordinal);

        // Confinement + egress + no interactivity.
        Assert.Contains("PowerShell 5.1", prompt, StringComparison.Ordinal);
        Assert.Contains("HTTP", prompt, StringComparison.Ordinal);
        Assert.Contains("Read-Host", prompt, StringComparison.Ordinal);

        // Least privilege / scope minimization, and the arrays-not-booleans clarification.
        Assert.Contains("least privilege", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MINIMUM", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ARRAYS-OF-STRINGS", prompt, StringComparison.OrdinalIgnoreCase);

        // Name regex + reserved-field guidance.
        Assert.Contains(SkillSynthesizer.NamePattern, prompt, StringComparison.Ordinal);
        Assert.Contains("path", prompt, StringComparison.Ordinal);

        // The TWO-block contract: a json metadata block + a separate powershell code block.
        Assert.Contains("```json", prompt, StringComparison.Ordinal);
        Assert.Contains("```powershell", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Ctor_RejectsInvalidArguments()
    {
        var fake = new FakeLlmClient(FakeLlmClient.Text("x"));

        Assert.Throws<ArgumentNullException>(() => new SkillSynthesizer(null!, ReasoningModel));
        Assert.Throws<ArgumentException>(() => new SkillSynthesizer(fake, ""));
        Assert.Throws<ArgumentException>(() => new SkillSynthesizer(fake, "   "));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SkillSynthesizer(fake, ReasoningModel, maxTokens: 0));
    }
}
