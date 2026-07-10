using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Axon.Core;

namespace Axon.Skills;

/// <summary>
/// Synthesizes a brand-new skill proposal from a natural-language capability request (AXON_PRD.md §10.2 —
/// the self-extending differentiator). When Axon hits a capability no existing tool covers, the
/// <c>create_skill</c> meta-tool routes the request here; the synthesizer asks the reasoning model (Opus)
/// to author a Windows PowerShell 5.1 script that follows Axon's strict skill I/O convention, then parses
/// and validates the reply into a <see cref="SkillCandidate"/>.
///
/// <para><b>Structured output, the safe way.</b> This call reuses the <c>UntrustedReader</c> pattern: the
/// request carries an EMPTY tools array and <see cref="ToolChoice.None"/>, so synthesis is a pure
/// text-generation step that cannot itself take any action — it can only <em>describe</em> a skill. The
/// proposal is harmless until a human approves it at the gate and it passes a sandbox test; nothing here
/// runs the synthesized code. Output is accumulated from <see cref="TextDelta"/> events, exactly as the
/// reader does.</para>
///
/// <para>This type lives in <c>Axon.Skills</c> (which references only Core + Storage) and depends solely on
/// the Core <see cref="ILlmClient"/> abstraction, never the concrete Anthropic client — so it is fully
/// offline-testable against a scripted fake.</para>
/// </summary>
public sealed class SkillSynthesizer
{
    /// <summary>Default output budget for a synthesis turn (a skill is a small script, but leave headroom for code + schema).</summary>
    public const int DefaultMaxTokens = 4096;

    /// <summary>
    /// The required shape of a skill <c>name</c>: snake_case, starting with a lowercase letter, 3–49 chars.
    /// This is both instructed in the prompt and enforced in <see cref="TryParse"/>.
    /// </summary>
    public const string NamePattern = "^[a-z][a-z0-9_]{2,48}$";

    /// <summary>
    /// Input-schema property names that the §12 <c>CapabilityEnforcer.EnsureWithinScope</c> treats as
    /// filesystem paths and confines. A synthesized skill must NOT use any of these as a property name, or
    /// the enforcer would (mis)interpret a benign value as a path and reject the call. The synthesizer both
    /// instructs the model to avoid them and rejects a candidate that uses one.
    /// </summary>
    public static readonly IReadOnlyList<string> ReservedPathFieldNames = new[]
    {
        // MUST be a SUPERSET of the §12 CapabilityEnforcer's read+write path-field lists
        // (Axon.Safety/CapabilityEnforcer.cs). If the synthesizer allows a name the enforcer later confines,
        // the skill passes synthesis + the sandbox test (which bypasses the enforcer) but is PERMANENTLY
        // un-callable on reuse — the orchestrator's EnsureWithinScope classifies the field as a path and
        // throws ScopeViolationException. Keep these in lockstep with the enforcer's arrays.
        // enforcer ReadPathFieldNames:
        "path", "root", "file", "filepath", "filename", "dir", "directory", "folder", "source", "src",
        // enforcer WritePathFieldNames:
        "writepath", "outputpath", "outpath", "output", "destination", "dest", "target", "savepath", "saveto",
        // extra (harmless over-rejection):
        "input",
    };

    /// <summary>
    /// The TWO path-field names a file-transform skill is allowed (and expected) to use, despite their being
    /// reserved otherwise: <c>source</c> (the input file) and <c>destination</c> (the output file). For such a
    /// skill the §12 enforcer confining these to the declared <c>&lt;USERFILES&gt;</c> scope is exactly the
    /// desired behavior — and the trusted <see cref="SkillTool"/> stages the real files in/out around the
    /// sandbox. Every OTHER reserved name stays forbidden (a benign value would be mis-confined). Kept in sync
    /// with <see cref="SkillTool.StageInFields"/>/<see cref="SkillTool.StageOutFields"/>' canonical pair.
    /// </summary>
    public static readonly IReadOnlyList<string> FileTransformFieldNames = new[] { "source", "destination" };

    private static bool IsFileTransformField(string name)
    {
        foreach (string f in FileTransformFieldNames)
            if (string.Equals(name, f, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static readonly Regex NameRegex =
        new(NamePattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ILlmClient _client;
    private readonly string _reasoningModel;
    private readonly int _maxTokens;
    private readonly string? _effort;

    /// <param name="llm">The LLM client used to run the no-tools synthesis call.</param>
    /// <param name="reasoningModel">
    /// The reasoning model id (settings <c>ReasoningModel</c> = Opus). Opus accepts the effort param; this is
    /// the first use of the heavy model in the app, run only on a genuine capability gap.
    /// </param>
    /// <param name="maxTokens">Output token budget for the synthesized skill. Must be ≥ 1. Defaults to <see cref="DefaultMaxTokens"/>.</param>
    /// <param name="effort">Reasoning effort (Opus accepts <c>"high"</c>); null to omit. Haiku rejects this, but synthesis always runs on Opus.</param>
    public SkillSynthesizer(ILlmClient llm, string reasoningModel, int maxTokens = DefaultMaxTokens, string? effort = "high")
    {
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentException.ThrowIfNullOrWhiteSpace(reasoningModel);
        if (maxTokens < 1)
            throw new ArgumentOutOfRangeException(nameof(maxTokens), maxTokens, "maxTokens must be at least 1.");

        _client = llm;
        _reasoningModel = reasoningModel;
        _maxTokens = maxTokens;
        _effort = effort;
    }

    /// <summary>
    /// The outcome of a synthesis attempt: either a parsed <see cref="Candidate"/> or an <see cref="Error"/>
    /// describing why no usable skill could be produced. Synthesis never throws into the tool loop — a model
    /// that returns garbage, an illegal name, or malformed JSON yields a failure result the caller can report.
    /// </summary>
    public sealed record Result
    {
        /// <summary>True when synthesis produced a valid candidate.</summary>
        public bool Success => Candidate is not null;

        /// <summary>The parsed skill proposal, or null on failure.</summary>
        public SkillCandidate? Candidate { get; private init; }

        /// <summary>A human-readable failure reason, or null on success.</summary>
        public string? Error { get; private init; }

        internal static Result Ok(SkillCandidate candidate) => new() { Candidate = candidate };
        internal static Result Fail(string error) => new() { Error = error };
    }

    /// <summary>
    /// Asks the reasoning model to author a skill for <paramref name="capabilityRequest"/>, accumulates the
    /// reply, and parses it. Returns a success <see cref="Result"/> carrying a <see cref="SkillCandidate"/>,
    /// or a failure <see cref="Result"/> with an error string. Does NOT throw on a bad model reply.
    /// </summary>
    public async Task<Result> SynthesizeAsync(string capabilityRequest, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityRequest);

        var request = new LlmRequest(
            Model: _reasoningModel,
            System: new[] { new SystemBlock(BuildSystemPrompt(), CacheBreakpoint: false) },
            // No tools — synthesis is a pure description step and must not be able to act (mirrors UntrustedReader).
            Tools: Array.Empty<ToolDescriptor>(),
            Messages: new[] { Turn.User(new TurnText(capabilityRequest)) },
            MaxTokens: _maxTokens,
            Thinking: ThinkingMode.Off,
            Effort: _effort,             // Opus accepts the effort param (e.g. "high")
            ToolChoice: ToolChoice.None);

        var sb = new StringBuilder();
        // W4: attribute this call's spend to skill synthesis (real usage replaces the old flat $0.20 guess).
        using (SpendContext.UseFeature("skill-synth"))
            await foreach (var evt in _client.StreamAsync(request, ct).ConfigureAwait(false))
            {
                if (evt is TextDelta text)
                    sb.Append(text.Text);
            }

        var candidate = TryParse(sb.ToString(), out string? error);
        return candidate is not null ? Result.Ok(candidate) : Result.Fail(error ?? "Synthesis produced no usable skill.");
    }

    /// <summary>
    /// The system block that instructs the model to author a single Windows PowerShell 5.1 skill obeying
    /// Axon's I/O + least-privilege conventions and to return EXACTLY one fenced <c>```json</c> block.
    /// Internal so tests can assert its exact contract without reaching into request internals.
    /// </summary>
    internal static string BuildSystemPrompt()
    {
        // The printed "avoid these" list excludes source/destination — those are the SANCTIONED file-transform
        // fields (see the FILE-TRANSFORM paragraph + example below), not names to shun.
        var avoid = new List<string>();
        foreach (string n in ReservedPathFieldNames)
            if (!IsFileTransformField(n))
                avoid.Add(n);
        var reserved = string.Join(", ", avoid);
        return
            "You author a SINGLE Windows PowerShell 5.1 skill that Axon will run inside a locked-down, " +
            "no-admin sandbox. The skill is one self-contained script that obeys this strict I/O convention:\n" +
            "- INPUT: read ONE JSON object from stdin via `$in = [Console]::In.ReadToEnd() | ConvertFrom-Json`.\n" +
            "- OUTPUT: write the result as a single JSON object to stdout via `ConvertTo-Json`.\n" +
            "- EXIT: `exit 0` means success; any non-zero exit means failure.\n" +
            "- FILES: write ONLY under the current working directory (the sandbox workspace); never write elsewhere.\n" +
            "- NETWORK: make network calls ONLY over HTTP/HTTPS through the HTTP_PROXY / HTTPS_PROXY environment " +
            "variables, and ONLY to hosts you declare in scope.netHosts; no other egress is permitted.\n" +
            "- HEADLESS ONLY: the skill runs in an isolated sandbox with NO visible desktop. NEVER call " +
            "Read-Host or prompt; NEVER call Start-Process/Start-Job, launch an app, open a terminal/window, or " +
            "start any GUI — such processes are invisible and are KILLED the instant the skill returns, so they " +
            "accomplish nothing. Do data/file work only. (If a request fundamentally needs to open an app or " +
            "terminal, it is NOT something a skill can do.) Do not rely on profiles or external modules beyond " +
            "what ships with Windows PowerShell 5.1.\n\n" +
            "Reply with EXACTLY TWO fenced code blocks, in this order, and nothing else that matters:\n" +
            "1) A ```json block: the skill METADATA object — its fields are name, description, inputSchema, scope, " +
            "exampleInput, ioSignature. Do NOT put the PowerShell code inside the JSON.\n" +
            "2) A ```powershell block: the FULL script body as raw PowerShell (this keeps you from having to " +
            "JSON-escape the script — just write normal PowerShell).\n\n" +
            "Field rules:\n" +
            "- name: snake_case matching " + NamePattern + " (a lowercase letter, then lowercase letters/digits/" +
            "underscores; 3-49 chars). Specific and unique.\n" +
            "- description: ONE short line describing what the skill does.\n" +
            "- inputSchema: a JSON Schema object (\"type\":\"object\" with \"properties\"). Its property names MUST " +
            "NOT be any of these reserved path-field names: " + reserved + ".\n" +
            "- scope: an object with EXACTLY six keys — THREE BOOLEANS (`requiresConfirmation`, `spendsMoney`, " +
            "`touchesUntrustedContent`) and THREE ARRAYS-OF-STRINGS (`fsRead`, `fsWrite`, `netHosts`). The three " +
            "arrays are LISTS — use [] when none; they are NEVER true/false. Request the MINIMUM (least " +
            "privilege): keep the arrays [] and the booleans false unless the script truly needs them. If the " +
            "script writes files, put the single literal token <WORKSPACE> in fsWrite. Set touchesUntrustedContent " +
            "true if it returns content fetched from the network/web/files.\n" +
            "- exampleInput: a concrete stdin JSON object conforming to inputSchema (used to test the skill).\n" +
            "- ioSignature: a short human-readable signature, e.g. {n:number} -> {doubled:number}.\n\n" +
            "FILE TRANSFORMS (convert/resize/rename/transcode/extract/… a file on disk): use EXACTLY two input " +
            "fields — `source` (absolute path of the input file) and `destination` (absolute path of the output " +
            "file) — and simply read `source` and write `destination` as ordinary file paths. Axon transparently " +
            "copies the real input into the sandbox and the produced output back out for you, so treat them as " +
            "normal paths and do NOT try to reach outside the working directory yourself. Declare scope " +
            "fsRead:[\"<USERFILES>\"] AND fsWrite:[\"<USERFILES>\"] (the literal token for the user's granted " +
            "folders). Because the creation test runs with NO pre-existing file, your script MUST, when `source` " +
            "does not exist, first create a small VALID sample of the expected type at `source` and then process " +
            "it — this keeps the skill self-testable. Use `source`/`destination` ONLY for real file transforms; " +
            "for every other skill keep using neutral field names and <WORKSPACE>.\n\n" +
            "EXAMPLE reply — a skill that doubles a number:\n" +
            "```json\n" +
            "{\n" +
            "  \"name\": \"double_number\",\n" +
            "  \"description\": \"Doubles the given number.\",\n" +
            "  \"inputSchema\": { \"type\": \"object\", \"properties\": { \"value\": { \"type\": \"number\" } }, \"required\": [\"value\"] },\n" +
            "  \"scope\": { \"requiresConfirmation\": false, \"spendsMoney\": false, \"fsRead\": [], \"fsWrite\": [], \"netHosts\": [], \"touchesUntrustedContent\": false },\n" +
            "  \"exampleInput\": { \"value\": 21 },\n" +
            "  \"ioSignature\": \"{value:number} -> {doubled:number}\"\n" +
            "}\n" +
            "```\n" +
            "```powershell\n" +
            "$in = [Console]::In.ReadToEnd() | ConvertFrom-Json\n" +
            "@{ doubled = [double]$in.value * 2 } | ConvertTo-Json\n" +
            "exit 0\n" +
            "```\n\n" +
            "EXAMPLE reply — a FILE-TRANSFORM skill (note source/destination + <USERFILES> + the self-provision " +
            "so it stays testable; paths may use forward slashes):\n" +
            "```json\n" +
            "{\n" +
            "  \"name\": \"png_to_jpg\",\n" +
            "  \"description\": \"Converts a PNG image to a JPG, flattening transparency onto white.\",\n" +
            "  \"inputSchema\": { \"type\": \"object\", \"properties\": { \"source\": { \"type\": \"string\" }, \"destination\": { \"type\": \"string\" } }, \"required\": [\"source\", \"destination\"] },\n" +
            "  \"scope\": { \"requiresConfirmation\": false, \"spendsMoney\": false, \"fsRead\": [\"<USERFILES>\"], \"fsWrite\": [\"<USERFILES>\"], \"netHosts\": [], \"touchesUntrustedContent\": false },\n" +
            "  \"exampleInput\": { \"source\": \"C:/axon-sample/in.png\", \"destination\": \"C:/axon-sample/out.jpg\" },\n" +
            "  \"ioSignature\": \"{source:path, destination:path} -> {destination:path}\"\n" +
            "}\n" +
            "```\n" +
            "```powershell\n" +
            "Add-Type -AssemblyName System.Drawing\n" +
            "$in = [Console]::In.ReadToEnd() | ConvertFrom-Json\n" +
            "$src = $in.source\n" +
            "$dst = $in.destination\n" +
            "if (-not (Test-Path $src)) {\n" +
            "  $sample = New-Object System.Drawing.Bitmap 8,8\n" +
            "  $sample.SetPixel(0,0,[System.Drawing.Color]::CornflowerBlue)\n" +
            "  $sample.Save($src,[System.Drawing.Imaging.ImageFormat]::Png); $sample.Dispose()\n" +
            "}\n" +
            "$img = [System.Drawing.Image]::FromFile($src)\n" +
            "$flat = New-Object System.Drawing.Bitmap $img.Width,$img.Height\n" +
            "$g = [System.Drawing.Graphics]::FromImage($flat)\n" +
            "$g.Clear([System.Drawing.Color]::White)\n" +
            "$g.DrawImage($img,0,0,$img.Width,$img.Height)\n" +
            "$g.Dispose()\n" +
            "$flat.Save($dst,[System.Drawing.Imaging.ImageFormat]::Jpeg)\n" +
            "$flat.Dispose(); $img.Dispose()\n" +
            "@{ destination = $dst; ok = $true } | ConvertTo-Json\n" +
            "exit 0\n" +
            "```";
    }

    /// <summary>
    /// Extracts and validates a <see cref="SkillCandidate"/> from a raw model reply. Pulls the LAST fenced
    /// <c>```json</c> block (falling back to the first '{' … matching last '}' if no fence is present),
    /// parses it, and validates the name regex + required fields + that <c>inputSchema</c>/<c>exampleInput</c>
    /// themselves parse as JSON and avoid reserved path field-names. Returns the candidate on success, or
    /// null with <paramref name="error"/> set on any problem. NEVER throws — a bad reply is a reportable
    /// failure, not an exception in the tool loop.
    /// </summary>
    internal static SkillCandidate? TryParse(string modelText, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(modelText))
        {
            error = "The model returned no text.";
            return null;
        }

        string? json = ExtractJsonObject(modelText);
        if (json is null)
        {
            error = "Could not find a JSON object in the model reply (expected a fenced ```json block).";
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            error = "The model's JSON block did not parse: " + ex.Message;
            return null;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "The model's JSON block was not an object.";
                return null;
            }

            if (!TryGetString(root, "name", out string name, out error)) return null;
            if (!NameRegex.IsMatch(name))
            {
                error = $"Skill name '{name}' is not a valid snake_case name matching {NamePattern}.";
                return null;
            }

            if (!TryGetString(root, "description", out string description, out error)) return null;
            if (!TryGetString(root, "ioSignature", out string ioSignature, out error)) return null;

            // inputSchema must be a JSON object; preserve its raw text and reject reserved property names.
            if (!root.TryGetProperty("inputSchema", out JsonElement schemaElem) ||
                schemaElem.ValueKind != JsonValueKind.Object)
            {
                error = "Field 'inputSchema' is missing or is not a JSON object.";
                return null;
            }
            string inputSchemaJson = schemaElem.GetRawText();
            if (FindReservedFieldName(schemaElem, out string? offending))
            {
                error = $"Field 'inputSchema' uses the reserved path field-name '{offending}'; " +
                        "rename it to a neutral property name.";
                return null;
            }

            // exampleInput must itself be a JSON object (it is fed to the skill on stdin during the test run).
            if (!root.TryGetProperty("exampleInput", out JsonElement exampleElem) ||
                exampleElem.ValueKind != JsonValueKind.Object)
            {
                error = "Field 'exampleInput' is missing or is not a JSON object.";
                return null;
            }
            string exampleInputJson = exampleElem.GetRawText();

            // scope is an object describing the requested least-privilege capabilities.
            if (!root.TryGetProperty("scope", out JsonElement scopeElem) ||
                scopeElem.ValueKind != JsonValueKind.Object)
            {
                error = "Field 'scope' is missing or is not a JSON object.";
                return null;
            }
            CapabilityScope scope;
            try
            {
                scope = ParseScope(scopeElem);
            }
            catch (JsonException ex)
            {
                error = "Field 'scope' did not parse: " + ex.Message;
                return null;
            }

            // CODE comes from a separate ```powershell block (so the model never has to JSON-escape a multi-line
            // script — the #1 cause of malformed-JSON synthesis failures in the field); fall back to an embedded
            // "code" string for older single-block replies. Checked LAST so metadata errors surface first.
            string? code = ExtractCodeBlock(modelText);
            if (string.IsNullOrWhiteSpace(code) &&
                root.TryGetProperty("code", out JsonElement codeElem) && codeElem.ValueKind == JsonValueKind.String)
            {
                code = codeElem.GetString();
            }
            if (string.IsNullOrWhiteSpace(code))
            {
                error = "No PowerShell code found — expected a ```powershell block with the script.";
                return null;
            }

            return new SkillCandidate(
                Name: name,
                Description: description,
                InputSchemaJson: inputSchemaJson,
                Code: code!,
                Scope: scope,
                ExampleInputJson: exampleInputJson,
                IoSignature: ioSignature);
        }
    }

    // ── Internals ────────────────────────────────────────────────────────────

    /// <summary>Reads a required, non-empty string property; sets <paramref name="error"/> and returns false otherwise.</summary>
    private static bool TryGetString(JsonElement obj, string field, out string value, out string? error)
    {
        value = string.Empty;
        error = null;
        if (!obj.TryGetProperty(field, out JsonElement elem) || elem.ValueKind != JsonValueKind.String)
        {
            error = $"Field '{field}' is missing or is not a string.";
            return false;
        }
        value = elem.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = $"Field '{field}' is empty.";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Maps the model's <c>scope</c> object onto a <see cref="CapabilityScope"/>, defaulting any omitted
    /// field to the least-privilege value (false / empty). Booleans must be true/false; the list fields are
    /// string arrays.
    /// </summary>
    private static CapabilityScope ParseScope(JsonElement scope) =>
        new(
            RequiresConfirmation: GetBool(scope, "requiresConfirmation"),
            SpendsMoney: GetBool(scope, "spendsMoney"),
            FsRead: GetStringList(scope, "fsRead"),
            FsWrite: GetStringList(scope, "fsWrite"),
            NetHosts: GetStringList(scope, "netHosts"),
            TouchesUntrustedContent: GetBool(scope, "touchesUntrustedContent"));

    private static bool GetBool(JsonElement obj, string field)
    {
        // An omitted boolean defaults to false (least privilege); a present one must be a real true/false.
        if (!obj.TryGetProperty(field, out JsonElement e) || e.ValueKind == JsonValueKind.Null)
            return false;
        return e.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new JsonException($"Field '{field}' must be a boolean, got {e.ValueKind}."),
        };
    }

    private static IReadOnlyList<string> GetStringList(JsonElement obj, string field)
    {
        if (!obj.TryGetProperty(field, out JsonElement arr) || arr.ValueKind == JsonValueKind.Null)
            return Array.Empty<string>();

        // LENIENT (real models drift from the schema): a boolean — the model answering "does it read files?"
        // with true/false instead of a path list — maps to the least-privilege empty list (the sandbox confines
        // to the workspace regardless). A bare string becomes a one-element list. Only these coercions; an array
        // is read normally, skipping any non-string entries rather than throwing the whole synthesis away.
        switch (arr.ValueKind)
        {
            case JsonValueKind.True:
            case JsonValueKind.False:
                return Array.Empty<string>();
            case JsonValueKind.String:
                string? one = arr.GetString();
                return string.IsNullOrWhiteSpace(one) ? Array.Empty<string>() : new[] { one };
            case JsonValueKind.Array:
                break;
            default:
                throw new JsonException($"Field '{field}' must be an array of strings, got {arr.ValueKind}.");
        }

        var list = new List<string>();
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                continue; // skip a stray non-string entry rather than rejecting the whole skill
            string? s = item.GetString();
            if (!string.IsNullOrWhiteSpace(s))
                list.Add(s);
        }
        return list;
    }

    /// <summary>
    /// Returns true if the input-schema's <c>properties</c> object declares any property whose name is a
    /// reserved path field-name (case-insensitive), and reports the first offender.
    /// </summary>
    private static bool FindReservedFieldName(JsonElement schema, out string? offending)
    {
        offending = null;
        if (!schema.TryGetProperty("properties", out JsonElement props) || props.ValueKind != JsonValueKind.Object)
            return false;

        foreach (JsonProperty prop in props.EnumerateObject())
        {
            // source/destination are the SANCTIONED file-transform fields (staged in/out by SkillTool); allow them.
            if (IsFileTransformField(prop.Name))
                continue;
            foreach (string reserved in ReservedPathFieldNames)
            {
                if (string.Equals(prop.Name, reserved, StringComparison.OrdinalIgnoreCase))
                {
                    offending = prop.Name;
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Extracts the candidate JSON text: the LAST fenced <c>```json</c> (or bare <c>```</c>) block, falling
    /// back to the substring from the first '{' to the matching last '}' when no fence is present. Returns
    /// null when neither yields anything object-shaped.
    /// </summary>
    private static string? ExtractJsonObject(string text)
    {
        // Prefer an explicitly json-labelled fenced block — with code now in its OWN ```powershell block, the
        // ```json block is the clean metadata object (no embedded script to break the parse).
        var jsonFence = Regex.Match(
            text, "```json[ \\t]*\\r?\\n(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (jsonFence.Success)
        {
            string inner = jsonFence.Groups[1].Value.Trim();
            if (inner.Length > 0)
                return inner;
        }

        // Fallback for a bare-JSON reply (no fence): first '{' to the matching last '}'.
        int open = text.IndexOf('{');
        int close = text.LastIndexOf('}');
        if (open >= 0 && close > open)
            return text.Substring(open, close - open + 1);

        return null;
    }

    /// <summary>
    /// Extracts the skill's PowerShell body from a fenced <c>```powershell</c> (or <c>pwsh</c>/<c>ps1</c>/
    /// <c>ps</c>) block. Returning the script in its own code fence means the model never has to JSON-escape a
    /// multi-line script — the cause of the malformed-JSON synthesis failures observed in the field. Returns
    /// null when no such block is present (the caller then falls back to an embedded <c>code</c> field).
    /// </summary>
    private static string? ExtractCodeBlock(string text)
    {
        var m = Regex.Match(
            text, "```(?:powershell|pwsh|ps1|ps)[ \\t]*\\r?\\n(.*?)```",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (m.Success)
        {
            string inner = m.Groups[1].Value.Trim();
            if (inner.Length > 0)
                return inner;
        }
        return null;
    }
}

/// <summary>
/// §12 RAISE-THE-BAR mitigation for a known gap: <c>SkillTool.cs</c> (around the sandbox-run env block) sets
/// ONLY <c>HTTP_PROXY</c>/<c>HTTPS_PROXY</c> for a skill process that declared <c>netHosts</c>, and
/// <c>RestrictedTokenSandbox</c> has ZERO network enforcement of its own — the proxy is honored purely
/// COOPERATIVELY, by whatever the synthesized script happens to call. This scanner runs at
/// synthesis-VALIDATION time (see <c>SkillManager.CreateSkillAsync</c>/<c>EditSkillAsync</c>, right after a
/// candidate is synthesized and BEFORE it is ever shown to the human for approval) and REJECTS a candidate
/// whose body contains a construct that routinely bypasses a cooperative proxy: raw sockets, a
/// WebRequest/WebClient/BITS transfer that never looks at the proxy env vars, a native curl/wget invocation
/// with no visible proxy-env awareness, a raw IP-literal URL (defeats the human's ability to review a
/// hostname), or an explicit <c>-Proxy $null</c>. A rejection carries a re-synthesis hint so the model can
/// retry with a compliant rewrite (mirrors the reserved-name-guard rejection shape).
///
/// <para><b>This is a raise-the-bar mitigation, not a guarantee — say so plainly.</b> It is regex-based static
/// analysis over the synthesized PowerShell TEXT: string-built calls, base64/char-code obfuscation, or a
/// bypass technique this list does not yet know about can all evade it. It must NEVER be used to weaken —
/// and does not replace — the human-approval gate (§12 layer 3): a clean scan is a PRECONDITION for showing
/// the code for approval, not a substitute for the human actually reading it (which is why a NetHosts skill
/// also gets an explicit "enforcement is cooperative, review the code" line in the approval detail — see
/// <c>SkillManager.HumanScope</c>). <c>Invoke-WebRequest</c>/<c>Invoke-RestMethod</c> are deliberately NOT
/// flagged: both honor the process's <c>HTTP_PROXY</c>/<c>HTTPS_PROXY</c> environment variables by default,
/// which is exactly the cooperative mechanism <c>SkillTool.cs</c> sets up.</para>
/// </summary>
internal static class SkillNetworkScanner
{
    /// <summary>One flagged construct: a short label (used in the rejection/audit text) plus the pattern that trips it.</summary>
    internal sealed record Rule(string Label, Regex Pattern);

    // ONE shared constant (per the §12 remarks above) — SkillManager's create/edit validation paths are the
    // only callers, so there is exactly one place that defines "what counts as a proxy bypass".
    internal static readonly IReadOnlyList<Rule> Rules = new[]
    {
        new Rule("raw socket namespace (System.Net.Sockets)",
            new Regex(@"System\.Net\.Sockets", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        new Rule("raw TCP socket (TcpClient)",
            new Regex(@"\bTcpClient\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        new Rule("raw UDP socket (UdpClient)",
            new Regex(@"\bUdpClient\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        new Rule("raw Socket class",
            new Regex(@"New-Object\s+(?:System\.)?Net\.Sockets\.Socket\b|\[(?:System\.)?Net\.Sockets\.Socket\]",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        new Rule("[Net.WebRequest]::Create (does not read HTTP_PROXY/HTTPS_PROXY by default)",
            new Regex(@"\[(?:System\.)?Net\.WebRequest\]\s*::\s*Create",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        new Rule("System.Net.WebClient (does not read HTTP_PROXY/HTTPS_PROXY by default)",
            new Regex(@"New-Object\s+(?:System\.)?Net\.WebClient\b|\[(?:System\.)?Net\.WebClient\]",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        new Rule("Start-BitsTransfer (does not honor the process proxy env vars)",
            new Regex(@"\bStart-BitsTransfer\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        new Rule("raw IP-literal URL (declare a hostname in netHosts instead)",
            new Regex(@"https?://\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        new Rule("-Proxy $null (explicitly disables the sandbox's proxy)",
            new Regex(@"-Proxy\s+\$null", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
    };

    // curl.exe/wget.exe are flagged ONLY when the body shows no visible awareness of the proxy env vars —
    // Invoke-WebRequest/Invoke-RestMethod are NEVER flagged (see class remarks: they honor HTTP(S)_PROXY by
    // default, which is the exact cooperative mechanism this sandbox relies on).
    private static readonly Regex CurlOrWgetExe =
        new(@"\bcurl\.exe\b|\bwget\.exe\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ProxyEnvRead =
        new(@"\$env:HTTPS?_PROXY", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Scans a synthesized skill body for proxy-bypassing/raw-socket constructs. Returns an EMPTY list when
    /// the body is clean; otherwise one human-readable violation string per tripped rule — used both as the
    /// model-facing re-synthesis hint and the audit-log detail. Never throws.
    /// </summary>
    internal static IReadOnlyList<string> Scan(string? code)
    {
        if (string.IsNullOrEmpty(code))
            return Array.Empty<string>();

        var hits = new List<string>();
        foreach (Rule rule in Rules)
            if (rule.Pattern.IsMatch(code))
                hits.Add(rule.Label);

        if (CurlOrWgetExe.IsMatch(code) && !ProxyEnvRead.IsMatch(code))
            hits.Add("curl.exe/wget.exe with no visible $env:HTTP_PROXY/$env:HTTPS_PROXY use");

        return hits;
    }
}
