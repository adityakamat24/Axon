using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;

namespace Axon.Skills;

/// <summary>
/// A previously-approved, trust-pinned skill exposed to the model as a live <see cref="ITool"/>
/// (AXON_PRD.md §8 tier 1 / §10 — the self-extending differentiator's REUSE path). Once a synthesized
/// skill has passed the human approval gate, a sandbox test, and registration, its persisted
/// <see cref="SkillRecord"/> is wrapped in one of these so the model can call it by name forever after.
///
/// <para><b>Every execution re-runs the full §12 confinement.</b> A <see cref="SkillTool"/> never trusts a
/// stored skill on its history. On each call it:</para>
/// <list type="number">
///   <item><b>Re-verifies the trust pin (§12 layer 4).</b> Before any code can run, the
///   <see cref="ITrustPin"/> recomputes the hash of <see cref="SkillRecord.CodeBody"/> and compares it to
///   the pinned <see cref="SkillRecord.ContentHash"/>. If the body has mutated since approval the call is
///   refused with an error and <b>the sandbox is never started</b> — an approved skill that changed under
///   us must be re-approved by a human, not executed.</item>
///   <item><b>Runs the body in the restricted-token sandbox (§12 layer 2).</b> The PowerShell 5.1 recipe
///   the Stage-1 tests pinned down is reused verbatim — launch
///   <c>%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe</c> with
///   <c>-NoProfile -NonInteractive -NoLogo -ExecutionPolicy Bypass -File &lt;ws&gt;\skill.ps1</c>, feed the
///   tool input as one JSON object on stdin, and pass an EXPLICIT environment that keeps the few parent
///   vars PowerShell needs and redirects every location PS writes to on its own (TEMP/TMP, LOCALAPPDATA,
///   APPDATA, PSModuleAnalysisCachePath) INTO the write-confined per-run workspace. The sandbox PHYSICALLY
///   confines writes to that workspace regardless of what the skill's declared scope claims.</item>
///   <item><b>Brokers network egress (§12 layer 2).</b> When the skill declares
///   <see cref="CapabilityScope.NetHosts"/>, an <see cref="IEgressBroker"/> is spun up for exactly those
///   hosts and its loopback proxy is injected as <c>HTTP_PROXY</c>/<c>HTTPS_PROXY</c>, so the only route
///   off-box is the host-allowlisted broker. The broker is disposed when the run completes.</item>
///   <item><b>Isolates untrusted output (§12 layer 5).</b> When the skill's scope marks
///   <see cref="CapabilityScope.TouchesUntrustedContent"/>, its stdout is returned with
///   <see cref="ToolResult.ContentIsUntrusted"/> set, so the orchestrator routes it through the
///   untrusted-content reader rather than straight into the privileged context.</item>
/// </list>
///
/// <para>The descriptor advertises the skill at <see cref="ToolTier.KnownSkill"/> with the skill's declared
/// <see cref="CapabilityScope"/> (which includes the per-run workspace under its
/// <see cref="CapabilityScope.FsWrite"/> roots, so it honestly registers as a write-capable, readiness-gated
/// tool). This type lives in <c>Axon.Skills</c> (Core + Storage only) and depends solely on the Core
/// <see cref="ISandbox"/>/<see cref="ITrustPin"/>/<see cref="IEgressBroker"/> abstractions, so it is fully
/// offline-testable against fakes; the real <c>RestrictedTokenSandbox</c>/<c>TrustPin</c>/<c>EgressBroker</c>
/// are injected by App composition.</para>
/// </summary>
public sealed class SkillTool : ITool
{
    /// <summary>Wall-clock budget for a single skill run. On overrun the sandbox kills the job tree and returns
    /// exit 124. Set to 45s (not 30s): a COLD first run pays PowerShell 5.1's restricted-token init + module-cache
    /// build, which alone can approach 30s, so a legitimate first conversion was at risk of being cut off.</summary>
    public const int RunTimeoutMs = 45_000;

    private readonly SkillRecord _record;
    private readonly ISandbox _sandbox;
    private readonly ITrustPin _trustPin;
    private readonly IAppKeyProvider _appKeyProvider;
    private readonly Func<CapabilityScope, IEgressBroker?> _egressFactory;
    private readonly string _skillsWorkspaceRoot;
    private readonly IReadOnlyList<string> _realFileRoots;
    private readonly bool _isProbe;

    // ── File-staging contract (the universal "operate on real files" path) ──────────────────────────────
    // The untrusted skill body is ALWAYS physically confined to its per-run workspace (the sandbox token blocks
    // every write outside it, regardless of declared scope). To let a skill nonetheless transform the user's
    // REAL files, this trusted tool brokers the I/O: it copies the named input file(s) INTO <ws>\in and rewrites
    // the skill's stdin to point there, then after a clean run PUBLISHES the produced <ws>\out file(s) back to
    // the real destination — validated against the app's granted file roots. The skill therefore only ever sees
    // workspace paths; the real-file copy in/out happens here, in trusted code, within the same boundary the
    // action tools use. Field names are matched case-insensitively and only ABSOLUTE-path values are staged, so
    // a non-file field that merely happens to be named "input"/"output" (carrying data like "jpg") is untouched.
    private static readonly HashSet<string> StageInFields =
        new(StringComparer.OrdinalIgnoreCase) { "source", "src", "input", "inputpath", "sourcepath", "infile", "inputfile" };
    private static readonly HashSet<string> StageOutFields =
        new(StringComparer.OrdinalIgnoreCase) { "destination", "dest", "output", "outputpath", "destinationpath", "outfile", "outputfile" };

    /// <param name="record">The persisted, approved skill this tool runs (its body, scope, content hash, …).</param>
    /// <param name="sandbox">The OS-level confinement the skill body runs under (real: <c>RestrictedTokenSandbox</c>).</param>
    /// <param name="trustPin">Recomputes + verifies the skill body's content hash before each run (§12 layer 4).</param>
    /// <param name="appKeyProvider">
    /// Supplies the DPAPI-protected application HMAC key the KEYED trust-pin is verified under before each run, so a
    /// body swapped in <c>axon.db</c> (or a pin sealed under another machine's key) fails verification and never runs.
    /// </param>
    /// <param name="egressFactory">
    /// Produces an <see cref="IEgressBroker"/> for a given scope when the skill needs network, or null when it
    /// does not (an empty <see cref="CapabilityScope.NetHosts"/> never gets a broker). The returned broker is
    /// owned by this run and disposed after it; passing a factory that returns null for net-less scopes keeps
    /// the no-network path free of any listener.
    /// </param>
    /// <param name="skillsWorkspaceRoot">Root directory under which each run gets its own isolated workspace.</param>
    /// <param name="realFileRoots">
    /// The directories this tool may PUBLISH staged outputs into and copy staged inputs from — the SAME granted
    /// file roots the action tools use (e.g. user profile + D:\). A produced output whose real destination
    /// resolves outside these roots is refused (fail-closed), so the trusted staging can never write outside the
    /// approved boundary. When empty, no real-file publishing occurs.
    /// </param>
    /// <param name="isProbe">
    /// True ONLY for the transient tool the <see cref="SkillManager"/> runs as the creation-time sandbox TEST.
    /// In probe mode a missing staged input is tolerated (the skill self-provisions a sample so it is testable
    /// with no pre-existing files) and outputs are NOT published to real destinations (the example input is
    /// synthetic — the test only verifies the body runs confined and exits cleanly). A real reuse run (the
    /// default) errors on a missing input and publishes its outputs.
    /// </param>
    public SkillTool(
        SkillRecord record,
        ISandbox sandbox,
        ITrustPin trustPin,
        IAppKeyProvider appKeyProvider,
        Func<CapabilityScope, IEgressBroker?> egressFactory,
        string skillsWorkspaceRoot,
        IReadOnlyList<string>? realFileRoots = null,
        bool isProbe = false)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentNullException.ThrowIfNull(trustPin);
        ArgumentNullException.ThrowIfNull(appKeyProvider);
        ArgumentNullException.ThrowIfNull(egressFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillsWorkspaceRoot);

        _record = record;
        _sandbox = sandbox;
        _trustPin = trustPin;
        _appKeyProvider = appKeyProvider;
        _egressFactory = egressFactory;
        _skillsWorkspaceRoot = skillsWorkspaceRoot;
        _realFileRoots = realFileRoots ?? Array.Empty<string>();
        _isProbe = isProbe;

        Descriptor = new ToolDescriptor(
            Name: record.Name,
            Description: record.Description,
            InputSchema: ParseInputSchema(record.IoSignature),
            Tier: ToolTier.KnownSkill,
            Scope: record.Scope);
    }

    /// <inheritdoc />
    public ToolDescriptor Descriptor { get; }

    /// <inheritdoc />
    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        // (1) §12 layer 4: re-verify the KEYED trust pin BEFORE anything runs. A body that no longer matches
        // the HMAC pin that was approved (tampered body OR a foreign key) must be re-approved by a human — we
        // refuse and DO NOT start the sandbox. The key is fetched transiently and zeroed immediately after.
        if (!VerifyKeyedPin())
        {
            return ToolResult.Error(
                toolUseId,
                $"Skill '{_record.Name}' trust-pin failed: its code no longer matches the approved content hash; " +
                "re-approval required before it can run again.");
        }

        // (2) A fresh, isolated per-run workspace: <root>\<id>\run-<guid>, plus the subdirs the PowerShell
        // recipe redirects its own temp/cache/appdata writes into (created BEFORE launch so GetTempFileName
        // and PS init can write into them under the restricted token).
        string runWorkspace = Path.Combine(_skillsWorkspaceRoot, _record.Id, "run-" + Guid.NewGuid().ToString("N"));
        string tmpDir = Path.Combine(runWorkspace, "_tmp");
        string localDir = Path.Combine(runWorkspace, "_local");
        string appdataDir = Path.Combine(runWorkspace, "_appdata");
        string modCacheDir = Path.Combine(localDir, "modcache");
        string inDir = Path.Combine(runWorkspace, "in");
        string outDir = Path.Combine(runWorkspace, "out");

        IEgressBroker? broker = null;
        try
        {
            Directory.CreateDirectory(runWorkspace);
            Directory.CreateDirectory(tmpDir);
            Directory.CreateDirectory(localDir);
            Directory.CreateDirectory(appdataDir);
            Directory.CreateDirectory(modCacheDir);
            Directory.CreateDirectory(inDir);
            Directory.CreateDirectory(outDir);

            // STAGE-IN: copy any named real input file into <ws>\in and rewrite the skill's stdin to the
            // workspace path, so the untrusted body reads only the workspace copy. Captures the out-mapping
            // (workspace path → real destination) to publish after a clean run. A real run with a missing input
            // is an error here (before the sandbox starts); the probe tolerates it (the skill self-provisions).
            var stage = StageInputs(input, inDir, outDir);
            if (stage.Error is not null)
                return ToolResult.Error(toolUseId, $"Skill '{_record.Name}' could not stage inputs: {stage.Error}");

            // (3) Write the verified body to <ws>\skill.ps1 — the -File target of the PowerShell recipe.
            string scriptPath = Path.Combine(runWorkspace, "skill.ps1");
            await File.WriteAllTextAsync(scriptPath, _record.CodeBody, ct).ConfigureAwait(false);

            // (4) Build the EXACT environment block Stage 1 validated, then add HTTP(S)_PROXY only when the
            // skill declared hosts (a net-less skill never gets a broker or proxy var).
            var env = BuildPowerShellEnv(tmpDir, localDir, appdataDir, modCacheDir);
            if (_record.Scope.NetHosts.Count > 0)
            {
                broker = _egressFactory(_record.Scope);
                if (broker is not null)
                {
                    string proxy = broker.ProxyEndpoint.ToString();
                    env["HTTP_PROXY"] = proxy;
                    env["HTTPS_PROXY"] = proxy;
                }
            }

            var spec = new SandboxSpec(
                WorkspaceDir: runWorkspace,
                Scope: _record.Scope,
                Executable: PowerShellExe,
                Args: new[] { "-NoProfile", "-NonInteractive", "-NoLogo", "-ExecutionPolicy", "Bypass", "-File", scriptPath },
                StdIn: stage.StdIn,
                Environment: env,
                TimeoutMs: RunTimeoutMs);

            // (5) Run the body under the sandbox.
            SandboxResult result = await _sandbox.RunAsync(spec, ct).ConfigureAwait(false);

            // (6) Map the sandbox result. The pass condition Stage 1 documented is exit 0 AND no scope
            // violation; anything else (non-zero exit, a blocked out-of-workspace write surfaced as
            // ScopeViolated, or a timeout's exit 124) is an error carrying the diagnostic text. A clean run's
            // stdout is the skill's JSON result; it is returned untrusted iff the skill's scope says it may
            // carry content from a file/network/other untrusted source (§12 layer 5).
            if (result.ExitCode != 0 || result.ScopeViolated)
            {
                string detail = !string.IsNullOrWhiteSpace(result.ViolationDetail)
                    ? result.ViolationDetail!
                    : !string.IsNullOrWhiteSpace(result.Stderr)
                        ? result.Stderr.Trim()
                        : result.Stdout.Trim();
                string reason = result.ScopeViolated ? "scope violation" : $"exit {result.ExitCode}";
                return ToolResult.Error(
                    toolUseId,
                    $"Skill '{_record.Name}' failed ({reason}): {detail}");
            }

            // PUBLISH-OUT: the body ran clean. For a real reuse run, copy each produced <ws>\out file back to its
            // real destination (validated against the granted file roots). The probe (creation test) skips this
            // — its destinations are synthetic, and the test only needed a clean confined run. When staging
            // published files, return a summary naming the REAL paths (the skill's own stdout references opaque
            // workspace paths, which mean nothing to the caller); otherwise return the body's stdout verbatim.
            if (!_isProbe && stage.OutMap.Count > 0)
            {
                var published = new List<string>();
                foreach ((string wsPath, string realPath) in stage.OutMap)
                {
                    if (!File.Exists(wsPath))
                        continue; // the skill chose not to produce this output
                    if (!IsWithinRoots(realPath))
                        return ToolResult.Error(
                            toolUseId,
                            $"Skill '{_record.Name}' produced an output for '{realPath}', which is outside your " +
                            "allowed folders; refused to write it.");
                    string? parent = Path.GetDirectoryName(realPath);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);
                    File.Copy(wsPath, realPath, overwrite: true);
                    published.Add(realPath);
                }

                string summary = JsonSerializer.Serialize(new
                {
                    status = published.Count > 0 ? "ok" : "no_output",
                    published,
                    detail = result.Stdout.Trim(),
                });
                return ToolResult.Ok(toolUseId, summary, untrusted: _record.Scope.TouchesUntrustedContent);
            }

            return ToolResult.Ok(toolUseId, result.Stdout, untrusted: _record.Scope.TouchesUntrustedContent);
        }
        catch (OperationCanceledException)
        {
            // An explicit caller cancel propagates as-is (the sandbox reserves this for ct cancel, not timeout).
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"Skill '{_record.Name}' could not run: {ex.Message}");
        }
        finally
        {
            // (7) Best-effort cleanup of the per-run workspace, and dispose the broker if we started one.
            if (broker is IDisposable disposable)
            {
                try { disposable.Dispose(); } catch { /* broker teardown is best-effort */ }
            }
            try
            {
                if (Directory.Exists(runWorkspace))
                    Directory.Delete(runWorkspace, recursive: true);
            }
            catch { /* a lingering temp file is not worth failing the run over */ }
        }
    }

    /// <summary>
    /// Verifies the record's KEYED trust pin against its body under the application HMAC key. The plaintext key
    /// is fetched transiently and zeroed immediately after the (constant-time) comparison so it never outlives
    /// the check. Returns <c>true</c> only for an unmodified body sealed under this machine's key (§12 layer 4).
    /// </summary>
    private bool VerifyKeyedPin()
    {
        byte[] key = _appKeyProvider.GetAuditHmacKey();
        try
        {
            return _trustPin.VerifyKeyed(_record.ContentHash, _record.CodeBody, key);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }

    // ── File staging (trusted broker around the untrusted body) ─────────────────────────────────────────

    /// <summary>The outcome of staging: the (possibly rewritten) stdin, the workspace→real publish map, and an error.</summary>
    private readonly record struct StageResult(string StdIn, List<(string WsPath, string RealPath)> OutMap, string? Error);

    /// <summary>
    /// Rewrites the skill's stdin so every named, absolute-path file argument points INTO the per-run workspace:
    /// a <see cref="StageInFields"/> field is copied to <c>&lt;ws&gt;\in</c> (so the body reads only the copy),
    /// and a <see cref="StageOutFields"/> field is redirected to <c>&lt;ws&gt;\out</c> (so the body writes inside
    /// the workspace), recording each redirected output so a clean run can publish it back to the real path.
    /// Only absolute-path string values are touched, so ordinary data fields (even ones named "input"/"output")
    /// pass through untouched. A real run with a missing input is reported as an error (the sandbox never
    /// starts); the probe tolerates it so a freshly-synthesized skill stays testable with no pre-existing files.
    /// A non-object stdin is returned verbatim.
    /// </summary>
    private StageResult StageInputs(JsonElement input, string inDir, string outDir)
    {
        var outMap = new List<(string WsPath, string RealPath)>();

        JsonObject? root;
        try { root = JsonNode.Parse(input.GetRawText()) as JsonObject; }
        catch { root = null; }
        if (root is null)
            return new StageResult(input.GetRawText(), outMap, null);

        foreach (KeyValuePair<string, JsonNode?> kvp in new List<KeyValuePair<string, JsonNode?>>(root))
        {
            if (kvp.Value is not JsonValue jv || jv.GetValueKind() != JsonValueKind.String)
                continue;
            string? value = jv.GetValue<string>();
            if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
                continue; // only absolute-path values are real file references worth staging

            if (StageInFields.Contains(kvp.Key))
            {
                string wsIn = Path.Combine(inDir, Path.GetFileName(value));
                if (File.Exists(value))
                    File.Copy(value, wsIn, overwrite: true);
                else if (!_isProbe)
                    return new StageResult(string.Empty, outMap, $"input file not found: {value}");
                // probe + missing input: leave <ws>\in empty; the skill self-provisions a sample to stay testable.
                root[kvp.Key] = wsIn;
            }
            else if (StageOutFields.Contains(kvp.Key))
            {
                string wsOut = Path.Combine(outDir, Path.GetFileName(value));
                outMap.Add((wsOut, value));
                root[kvp.Key] = wsOut;
            }
        }

        return new StageResult(root.ToJsonString(), outMap, null);
    }

    /// <summary>
    /// Directory-prefix containment (boundary-safe, drive-root aware) of <paramref name="candidate"/> within any
    /// of <see cref="_realFileRoots"/>. Fail-closed: an unresolvable path, or no roots at all, is "outside". This
    /// is the publish-time gate that keeps the trusted copy-out within the app's granted file boundary even
    /// though the §12 enforcer already vetted the original (real) destination against the skill's declared scope.
    /// </summary>
    private bool IsWithinRoots(string candidate)
    {
        if (_realFileRoots.Count == 0)
            return false;

        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)); }
        catch { return false; }

        char sep = Path.DirectorySeparatorChar;
        foreach (string root in _realFileRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
                continue;
            string resolved;
            try { resolved = Path.GetFullPath(root); }
            catch { continue; }
            // Keep a bare drive root ("D:\") intact; otherwise strip the trailing separator before comparing.
            string norm = (resolved.Length is 2 or 3 && resolved[1] == ':') ? resolved : Path.TrimEndingDirectorySeparator(resolved);
            if (string.Equals(full, norm, StringComparison.OrdinalIgnoreCase))
                return true;
            string withSep = norm.EndsWith(sep) ? norm : norm + sep;
            if (full.StartsWith(withSep, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // ── The pinned PowerShell launch recipe (validated by Stage 1's PowerShellSandboxTests) ──────────────

    /// <summary>Windows PowerShell 5.1 (never pwsh 7): <c>%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe</c>.</summary>
    private static string PowerShellExe =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>
    /// Builds the EXACT explicit environment Stage 1 validated: carry through only the handful of parent vars
    /// PowerShell needs to initialize and find its host/assemblies (<c>SystemRoot/windir/PATH/PATHEXT/COMSPEC</c>
    /// plus every <c>PROCESSOR_*</c>), and redirect everything PS writes to on its own
    /// (<c>TEMP/TMP/LOCALAPPDATA/APPDATA/PSModuleAnalysisCachePath</c>) into the write-confined per-run
    /// workspace subdirs — without which PS fails the restricting-SID write check during init and dies with
    /// STATUS_DLL_INIT_FAILED (0xC0000142) before the script runs. The dictionary is case-insensitive so an
    /// added <c>HTTP(S)_PROXY</c> can never collide with a carried-through key.
    /// </summary>
    private static Dictionary<string, string> BuildPowerShellEnv(string tmpDir, string localDir, string appdataDir, string modCacheDir)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // (1) Carry through the parent vars PowerShell needs (copy only when non-empty).
        foreach (string key in new[] { "SystemRoot", "windir", "PATH", "PATHEXT", "COMSPEC" })
        {
            string? v = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(v))
                env[key] = v;
        }
        // PROCESSOR_* (ARCHITECTURE/IDENTIFIER/LEVEL/REVISION) — copy whatever the parent exposes.
        foreach (System.Collections.DictionaryEntry de in Environment.GetEnvironmentVariables())
        {
            string key = (string)de.Key;
            if (key.StartsWith("PROCESSOR_", StringComparison.OrdinalIgnoreCase) && de.Value is string val)
                env[key] = val;
        }

        // (2) Redirect PS's own writes (temp files, module-analysis cache, appdata) into the workspace.
        env["TEMP"] = tmpDir;
        env["TMP"] = tmpDir;
        env["LOCALAPPDATA"] = localDir;
        env["APPDATA"] = appdataDir;
        env["PSModuleAnalysisCachePath"] = modCacheDir;

        return env;
    }

    /// <summary>
    /// Produces the JSON-schema <see cref="JsonElement"/> the descriptor advertises for the skill's stdin
    /// object. A skill persists its input contract as a JSON-schema object in
    /// <see cref="SkillRecord.IoSignature"/>; when that parses as a JSON object it is used verbatim, and when
    /// it does not (e.g. an older human-readable signature, or a malformed value) the tool falls back to a
    /// permissive <c>{ "type": "object" }</c> schema so the skill stays callable rather than being unloadable.
    /// </summary>
    private static JsonElement ParseInputSchema(string ioSignature)
    {
        if (!string.IsNullOrWhiteSpace(ioSignature))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(ioSignature);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                // Not JSON (a human-readable signature like "{n:number} -> {doubled:number}"): fall through.
            }
        }

        using JsonDocument permissive = JsonDocument.Parse("""{ "type": "object" }""");
        return permissive.RootElement.Clone();
    }
}
