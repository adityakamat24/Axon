using System.Text;
using System.Text.Json;
using Axon.Core;

namespace Axon.Execution;

/// <summary>
/// The <c>delegate_build</c> tool: hands a "build me X" task to an autonomous, CONFINED Claude Code session
/// (AXON_PRD.md — the code-as-action tier above one-off run_powershell + reusable skills). It is the highest-
/// blast-radius capability, so it follows the run_powershell idiom EXACTLY: a GUID-scoped workspace, a budget
/// pre-check (fail-closed), a forensic plan copy, ONE rich §12 confirmation it raises ITSELF (descriptor
/// RequiresConfirmation=false), and an audit row at every transition. On approval it launches the build as a
/// background job (via <see cref="BuildJobManager"/>) and RETURNS IMMEDIATELY — the voice loop is never blocked
/// for the minutes a build takes; completion is announced separately. FsWrite scope ⇒ dangerous ⇒ the registry
/// refuses it unless the §12 readiness gate is open.
/// </summary>
public sealed class DelegatedBuildTool : ITool
{
    public const string ToolName = "delegate_build";

    private readonly BuildJobManager _jobs;
    private readonly IConfirmationGate _gate;
    private readonly IAuditLog _audit;
    private readonly string _buildRoot;
    private readonly string _model;
    private readonly int _defaultMaxTurns;
    private readonly IReadOnlyList<string> _writeRoots; // existing-folder builds must stay inside these (user profile, D:\)

    public DelegatedBuildTool(
        BuildJobManager jobs, IConfirmationGate gate, IAuditLog audit,
        string buildRoot, string model, IReadOnlyList<string>? writeRoots = null, int defaultMaxTurns = 60)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentException.ThrowIfNullOrWhiteSpace(buildRoot);
        _jobs = jobs;
        _gate = gate;
        _audit = audit;
        _buildRoot = buildRoot;
        _model = string.IsNullOrWhiteSpace(model) ? "claude-sonnet-4-6" : model;
        _defaultMaxTurns = defaultMaxTurns > 0 ? defaultMaxTurns : 60;
        _writeRoots = writeRoots is { Count: > 0 } ? writeRoots : new[] { _buildRoot };

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Hand off a SUBSTANTIAL coding task to an autonomous coding agent (Claude Code) that works on its " +
                "own and reports back when done. TWO uses: (1) BUILD a new multi-file app/script/feature in a fresh " +
                "folder (\"build me a teleprompter app\", \"make a CLI that …\"); (2) POLISH/IMPROVE/FIX/ADD-A-FEATURE " +
                "to an EXISTING project — set 'target_dir' to that project's full path and the agent modifies it IN " +
                "PLACE (\"use Claude Code to polish my D:\\teleprompter\", \"add a dark mode to <project>\"). This is " +
                "the right tool whenever the user says to USE CLAUDE CODE to build/polish/improve something — NOT a " +
                "one-off shell command (run_powershell), a small reusable ability (create_skill), or merely OPENING a " +
                "terminal for the user. Pass 'capability' = a complete, self-contained description of the work + " +
                "requirements. The user approves the plan ONCE, then it runs unattended; you'll be told when it finishes.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "capability": { "type": "string", "description": "A complete, self-contained description of the work to do + requirements (this is the brief the coding agent receives)." },
                    "workspace_name": { "type": "string", "description": "A short folder name for a NEW build (e.g. 'teleprompter'). Ignored when target_dir is set." },
                    "target_dir": { "type": "string", "description": "OPTIONAL full path to an EXISTING project folder to work in (e.g. 'D:\\teleprompter'). When set, the agent modifies that folder IN PLACE; omit it to build in a fresh folder. Must be inside the user's allowed folders (user profile or D:)." },
                    "max_turns": { "type": "integer", "description": "Optional cap on the agent's work loop (cost lever); omit for the default." }
                  },
                  "required": ["capability"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.SystemCall,
            // FsWrite ⇒ IsDangerous ⇒ readiness-gated. RequiresConfirmation=false: the tool raises its OWN rich
            // plan-approval gate (no double prompt). SpendsMoney=false: the build runs on the Claude Code
            // SUBSCRIPTION, not the metered API, so it must NOT trip the orchestrator's API spend gate. Touches
            // untrusted content (the build pulls external code/deps).
            Scope: new CapabilityScope(
                RequiresConfirmation: false,
                SpendsMoney: false,
                FsRead: Array.Empty<string>(),
                FsWrite: new[] { _buildRoot },
                NetHosts: Array.Empty<string>(),
                TouchesUntrustedContent: true));
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? capability = ReadString(input, "capability");
        if (string.IsNullOrWhiteSpace(capability))
            return ToolResult.Error(toolUseId, "delegate_build needs 'capability' — describe what to build.");

        int maxTurns = ReadInt(input, "max_turns") ?? _defaultMaxTurns;
        if (maxTurns < 1) maxTurns = _defaultMaxTurns;

        string buildId = Guid.NewGuid().ToString("N");

        // Two modes: work IN an existing project (target_dir, modified in place) or BUILD in a fresh GUID folder.
        string? targetDir = ReadString(input, "target_dir");
        string ws, name;
        bool existing, createdFresh;
        if (!string.IsNullOrWhiteSpace(targetDir))
        {
            string full;
            try { full = Path.GetFullPath(targetDir!.Trim()); }
            catch (Exception ex) { return ToolResult.Error(toolUseId, $"that folder path isn't valid: {ex.Message}"); }
            if (!Directory.Exists(full))
                return ToolResult.Error(toolUseId, $"I couldn't find that folder: {full}. Tell me the exact existing directory.");
            if (!IsWithinRoots(full))
                return ToolResult.Error(toolUseId, "I can only run a build inside your allowed folders (your user profile or the D: drive); that path is outside them.");
            ws = full;
            existing = true;
            createdFresh = false;
            name = Sanitize(ReadString(input, "workspace_name") ?? new DirectoryInfo(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Name);
        }
        else
        {
            name = Sanitize(ReadString(input, "workspace_name") ?? "build");
            ws = Path.Combine(_buildRoot, $"{name}-{buildId[..8]}");
            try { Directory.CreateDirectory(ws); }
            catch (Exception ex) { return ToolResult.Error(toolUseId, $"couldn't create the build folder: {ex.Message}"); }
            existing = false;
            createdFresh = true;
        }

        string plan = ComposePlan(capability!, ws, existing);

        await AuditAsync("build.requested", ws, plan, $"name={name} existing={existing} model={_model} turns={maxTurns}", ct);

        // THE ONE §12 GATE: approve the plan + the scoped workspace + the bound. Manager-owned rich confirmation.
        // Detail = the summary box; ArgsPreview = the FULL build brief the agent receives (rendered, scrollable, in
        // the BuildPlanWindow — mirroring how run_powershell puts the full script in ArgsPreview for CodeReviewWindow).
        // For an existing project the user MUST see that their real files will be modified in place.
        string where = existing
            ? $"{ws}\n⚠ This is your EXISTING project — Claude Code will MODIFY the files in this folder."
            : ws;
        var req = new ConfirmationRequest(
            Title: existing ? $"Let Claude Code work in \"{name}\"?" : $"Build \"{name}\"?",
            Detail: $"Claude Code will run UNATTENDED in:\n{where}\n\nModel: {_model}  ·  up to {maxTurns} turns\nRuns on your Claude Code SUBSCRIPTION — not the metered API.",
            ToolName: ToolName,
            ArgsPreview: capability!.Trim());

        bool approved;
        try { approved = await _gate.RequestAsync(req, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { approved = false; }

        if (!approved)
        {
            if (createdFresh) TryDeleteEmpty(ws); // never delete the user's existing project
            await AuditAsync("build.declined", ws, plan, "user declined", ct);
            return ToolResult.Error(toolUseId, "Okay, I won't run that.");
        }

        await AuditAsync("build.started", ws, plan, $"name={name} existing={existing}", ct);
        _jobs.Start(new BuildSpec(buildId, name, ws, plan, _model, maxTurns));
        return ToolResult.Ok(toolUseId, $"Build started in \"{name}\". I'll let you know when it's done.");
    }

    /// <summary>Frames the user's capability description as the brief handed to Claude Code (workspace + a 'stop when done' instruction). For an existing project it tells the agent to MODIFY what's there, not start fresh.</summary>
    private static string ComposePlan(string capability, string ws, bool existing) =>
        existing
            ? $"You are working on an EXISTING project in the current directory ({ws}). Make the following changes, then stop:\n\n" +
              capability.Trim() +
              "\n\nWork autonomously on the files already here: read what exists first, make the changes, run/build/test as needed, and fix issues until it works. Do NOT start a new project from scratch and do NOT delete unrelated files. Make reasonable choices and note any assumptions in a short comment or the README."
            : $"You are building a project in the current directory ({ws}). Build the following completely, then stop:\n\n" +
              capability.Trim() +
              "\n\nWork autonomously: create the files, run/build/test as needed, and fix issues until it works. " +
              "Do not ask questions — make reasonable choices and note any assumptions in a short README.";

    /// <summary>True if <paramref name="fullPath"/> is inside one of the allowed write roots (an existing-folder build can't escape the user's granted area — same boundary the file tools use).</summary>
    private bool IsWithinRoots(string fullPath)
    {
        string p = NormalizeDir(fullPath);
        foreach (string root in _writeRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string r;
            try { r = NormalizeDir(Path.GetFullPath(root)); }
            catch { continue; }
            if (p.Equals(r, StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string NormalizeDir(string p) =>
        p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private Task AuditAsync(string action, string scope, string plan, string result, CancellationToken ct) =>
        _audit.AppendAsync(action, scope, Sha256Hex(plan), Trunc(result, 200), ct);

    private static string Sha256Hex(string s) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(s ?? ""))).ToLowerInvariant();

    private static void TryDeleteEmpty(string dir)
    {
        try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
        catch { /* best-effort */ }
    }

    private static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-');
        string s = sb.ToString().Trim('-');
        return s.Length == 0 ? "build" : (s.Length <= 40 ? s : s[..40]);
    }

    private static string Trunc(string s, int n) => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..n] + "…");

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int? ReadInt(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int s)) return s;
        return null;
    }
}
