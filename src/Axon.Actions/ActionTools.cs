using System.Text.Json;
using System.Runtime.Versioning;
using Axon.Core;

namespace Axon.Actions;

/// <summary>
/// The thirteen Tier-3 system <em>action</em> tools (AXON_PRD.md §8 tier 3): the action plane's "it acts"
/// capability. Each wraps a <see cref="SystemActions"/> method behind an <see cref="ITool"/> — a
/// prescriptive <see cref="ToolDescriptor"/> the model routes on, a JSON-schema input contract, the
/// <see cref="ToolTier.SystemCall"/> tier, and a least-privilege <see cref="CapabilityScope"/>.
///
/// <para><b>Confinement (§12 layer 1).</b> Every filesystem tool declares its <see cref="CapabilityScope.FsWrite"/>
/// AND <see cref="CapabilityScope.FsRead"/> rooted at the user profile, so the <see cref="ICapabilityEnforcer"/>
/// rejects any write/copy/move/delete whose target resolves outside that subtree BEFORE the tool runs. The
/// schema field names (<c>path</c>, <c>source</c>, <c>destination</c>) are exactly the names the enforcer
/// classifies as path arguments, so confinement actually bites. App/window/clipboard tools touch no files
/// and declare empty filesystem scope.</para>
///
/// <para><b>Confirmation (§12 layer 3).</b> The policy is narrow on purpose — only truly dangerous /
/// irreversible actions gate. STATIC confirm: <c>delete_file</c>, <c>close_app</c>, <c>close_window</c>.
/// STATIC no-confirm: <c>create_directory</c>, <c>copy_file</c>, <c>move_file</c>, <c>rename_file</c>,
/// <c>launch_app</c>, <c>focus_window</c>, <c>minimize_window</c>, <c>maximize_window</c>,
/// <c>write_clipboard</c>. <c>write_file</c> is DYNAMIC via <see cref="IConditionalConfirmation"/>: it
/// confirms ONLY when it would OVERWRITE an existing file; creating a brand-new file needs no dialog
/// (its descriptor flag stays false — the interface decides). Deletes go to the Recycle Bin, never a
/// permanent erase.</para>
///
/// <para>None of these tools spend money, and none surface untrusted content (their results are status
/// strings, not external bodies), so every result is <c>ContentIsUntrusted=false</c>.</para>
/// </summary>
internal static class ActionToolJson
{
    /// <summary>Parses a JSON-schema literal into the <see cref="JsonElement"/> a descriptor carries.</summary>
    public static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static string? OptString(JsonElement input, string name)
    {
        if (input.ValueKind == JsonValueKind.Object &&
            input.TryGetProperty(name, out JsonElement v) &&
            v.ValueKind == JsonValueKind.String)
        {
            string? s = v.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
        return null;
    }

    public static string ReqString(JsonElement input, string name)
    {
        string? s = OptString(input, name);
        if (s is null)
            throw new ArgumentException($"Required field '{name}' is missing or empty.");
        return s;
    }

    /// <summary>Reads a required string that MAY be empty (e.g. clipboard/file content), only rejecting absence.</summary>
    public static string ReqStringAllowEmpty(JsonElement input, string name)
    {
        if (input.ValueKind == JsonValueKind.Object &&
            input.TryGetProperty(name, out JsonElement v) &&
            v.ValueKind == JsonValueKind.String)
        {
            return v.GetString() ?? string.Empty;
        }
        throw new ArgumentException($"Required field '{name}' is missing.");
    }

    public static bool OptBool(JsonElement input, string name, bool fallback)
    {
        if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out JsonElement v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return fallback;
    }

    /// <summary>Reads an optional int field (JSON number or numeric string); returns <paramref name="fallback"/> when absent/unparseable.</summary>
    public static int OptInt(JsonElement input, string name, int fallback)
    {
        if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out JsonElement v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int sn)) return sn;
        }
        return fallback;
    }

    /// <summary>Reads a required window-handle field accepting a JSON number or numeric string.</summary>
    public static long ReqHwnd(JsonElement input, string name)
    {
        if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out JsonElement v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n)) return n;
            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long sn)) return sn;
        }
        throw new ArgumentException($"Required window handle '{name}' is missing or not a number.");
    }

    public static string Json(object value) => JsonSerializer.Serialize(value, Serialize);

    private static readonly JsonSerializerOptions Serialize = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    /// <summary>
    /// The filesystem-confined scope every file action shares, rooted at the host-supplied
    /// <paramref name="writeRoots"/> (e.g. user profile + D:\, or a configured override). Reads AND writes
    /// are confined to the same roots so the enforcer rejects any target resolving outside them.
    /// </summary>
    public static CapabilityScope FsScope(bool requiresConfirmation, IReadOnlyList<string> writeRoots) =>
        new(
            RequiresConfirmation: requiresConfirmation,
            SpendsMoney: false,
            FsRead: writeRoots,
            FsWrite: writeRoots,
            NetHosts: Array.Empty<string>(),
            TouchesUntrustedContent: false);

    /// <summary>The empty scope for app/window/clipboard tools: no files, no money, no network.</summary>
    public static CapabilityScope BareScope(bool requiresConfirmation) =>
        new(
            RequiresConfirmation: requiresConfirmation,
            SpendsMoney: false,
            FsRead: Array.Empty<string>(),
            FsWrite: Array.Empty<string>(),
            NetHosts: Array.Empty<string>(),
            TouchesUntrustedContent: false);
}

// ── FILE tools ────────────────────────────────────────────────────────────────

/// <summary>
/// Writes text to a file inside the granted write roots. DYNAMIC confirmation: confirms ONLY when it
/// would OVERWRITE an existing file (a brand-new file is silent). Field: <c>path</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WriteFileTool : ITool, IConditionalConfirmation, IConfirmationDetailProvider
{
    private readonly SystemActions _actions;
    public WriteFileTool(SystemActions actions, IReadOnlyList<string> writeRoots)
    {
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
        ArgumentNullException.ThrowIfNull(writeRoots);
        Descriptor = new(
            Name: "write_file",
            Description:
                "Use this when the user asks to save, write, or create a text file — e.g. \"save this to " +
                "notes.txt\", \"write a to-do list to my Desktop\". Writes UTF-8 text to an absolute path inside " +
                "your allowed folders, creating parent folders as needed. Set overwrite=true to replace an " +
                "existing file; otherwise an existing file is left untouched. Creating a new file is silent; " +
                "overwriting an existing file asks the user to confirm.",
            InputSchema: ActionToolJson.Schema("""
                {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "description": "Absolute file path to write, inside your allowed folders." },
                    "content": { "type": "string", "description": "Text content to write." },
                    "overwrite": { "type": "boolean", "description": "Replace an existing file (default false)." }
                  },
                  "required": ["path", "content"]
                }
                """),
            Tier: ToolTier.SystemCall,
            // Static flag stays FALSE: the IConditionalConfirmation implementation decides per-invocation.
            Scope: ActionToolJson.FsScope(requiresConfirmation: false, writeRoots));
    }

    public ToolDescriptor Descriptor { get; }

    /// <summary>
    /// Confirm ONLY when the resolved target already exists (an overwrite). The path is resolved with
    /// <see cref="Path.GetFullPath(string)"/> — the same normalization the enforcer uses — so existence is
    /// checked on the actual target. On any doubt (missing/invalid path) we fall toward NOT confirming a
    /// write that cannot overwrite anything; the scope enforcer and the tool's own overwrite guard still bite.
    /// This check is a synchronous read of the filesystem; it does no preparation, so it returns a completed
    /// task.
    /// </summary>
    public Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default)
    {
        string? raw = ActionToolJson.OptString(input, "path");
        if (string.IsNullOrWhiteSpace(raw))
            return Task.FromResult(false);
        try
        {
            return Task.FromResult(File.Exists(Path.GetFullPath(raw)));
        }
        catch
        {
            return Task.FromResult(false); // unresolvable path can overwrite nothing; the scope gate rejects it anyway
        }
    }

    /// <summary>
    /// W5 informed confirmations: names the EXACT path, the byte count of what's about to be written, AND
    /// — the email-send incident's core lesson — the timing/reversibility ("This OVERWRITES ... NOW ... a
    /// backup will be kept"), replacing the generic static Description the confirmation dialog showed before.
    /// Only returns a non-null detail when this call WOULD overwrite (mirrors <see cref="RequiresConfirmationAsync"/>'s
    /// own check); returns null otherwise so the gate's fallback (irrelevant here, since a non-overwrite never
    /// confirms) stays well-defined.
    /// </summary>
    public Task<string?> DescribeConfirmationAsync(JsonElement input, CancellationToken ct = default)
    {
        string? path = ActionToolJson.OptString(input, "path");
        string content = ActionToolJson.OptString(input, "content") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return Task.FromResult<string?>(null);

        long? existingBytes = null;
        try
        {
            string full = Path.GetFullPath(path);
            if (File.Exists(full))
                existingBytes = new FileInfo(full).Length;
        }
        catch { /* unresolvable path — the scope gate rejects it before ExecuteAsync anyway */ }

        string? detail = existingBytes is { } size
            ? $"This OVERWRITES the existing file at '{path}' ({size:N0} bytes) with {content.Length:N0} new " +
              "character(s), NOW. A backup of the current content will be kept and can be restored with " +
              "undo_last_file_write."
            : null; // brand-new file — RequiresConfirmationAsync never asks, so no detail is needed
        return Task.FromResult(detail);
    }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string path = ActionToolJson.ReqString(input, "path");
            string content = ActionToolJson.ReqStringAllowEmpty(input, "content");
            bool overwrite = ActionToolJson.OptBool(input, "overwrite", false);
            FileActionResult r = _actions.WriteTextFile(path, content, overwrite);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"write_file failed: {ex.Message}"));
        }
    }
}

/// <summary>Creates a directory inside the granted write roots. NO-CONFIRM. Field: <c>path</c>.</summary>
[SupportedOSPlatform("windows")]
public sealed class CreateDirectoryTool : ITool
{
    private readonly SystemActions _actions;
    public CreateDirectoryTool(SystemActions actions, IReadOnlyList<string> writeRoots)
    {
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
        ArgumentNullException.ThrowIfNull(writeRoots);
        Descriptor = new(
            Name: "create_directory",
            Description:
                "Use this when the user asks to make a new folder — e.g. \"create a folder called Taxes\", " +
                "\"make a Projects directory in Documents\". Creates a directory (and any missing parents) at an " +
                "absolute path inside your allowed folders. Reversible and benign, so it is not confirmed.",
            InputSchema: ActionToolJson.Schema("""
                {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "description": "Absolute directory path to create, inside your allowed folders." }
                  },
                  "required": ["path"]
                }
                """),
            Tier: ToolTier.SystemCall,
            Scope: ActionToolJson.FsScope(requiresConfirmation: false, writeRoots));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string path = ActionToolJson.ReqString(input, "path");
            FileActionResult r = _actions.CreateDirectory(path);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"create_directory failed: {ex.Message}"));
        }
    }
}

/// <summary>Copies a file inside the granted write roots. NO-CONFIRM. Fields: <c>source</c> + <c>destination</c>.</summary>
[SupportedOSPlatform("windows")]
public sealed class CopyFileTool : ITool
{
    private readonly SystemActions _actions;
    public CopyFileTool(SystemActions actions, IReadOnlyList<string> writeRoots)
    {
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
        ArgumentNullException.ThrowIfNull(writeRoots);
        Descriptor = new(
            Name: "copy_file",
            Description:
                "Use this when the user asks to copy or duplicate a file — e.g. \"copy this to my backup " +
                "folder\", \"duplicate this report\". Copies a file from source to destination, both absolute " +
                "paths inside your allowed folders, creating the destination folder as needed. Set " +
                "overwrite=true to replace an existing destination. Non-destructive (the original stays), so " +
                "it is not confirmed.",
            InputSchema: ActionToolJson.Schema("""
                {
                  "type": "object",
                  "properties": {
                    "source": { "type": "string", "description": "Absolute file path to copy from, inside your allowed folders." },
                    "destination": { "type": "string", "description": "Absolute path to copy to, inside your allowed folders." },
                    "overwrite": { "type": "boolean", "description": "Replace an existing destination (default false)." }
                  },
                  "required": ["source", "destination"]
                }
                """),
            Tier: ToolTier.SystemCall,
            Scope: ActionToolJson.FsScope(requiresConfirmation: false, writeRoots));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string source = ActionToolJson.ReqString(input, "source");
            string destination = ActionToolJson.ReqString(input, "destination");
            bool overwrite = ActionToolJson.OptBool(input, "overwrite", false);
            FileActionResult r = _actions.CopyFile(source, destination, overwrite);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"copy_file failed: {ex.Message}"));
        }
    }
}

/// <summary>Moves a file inside the granted write roots. NO-CONFIRM. Fields: <c>source</c> + <c>destination</c>.</summary>
[SupportedOSPlatform("windows")]
public sealed class MoveFileTool : ITool
{
    private readonly SystemActions _actions;
    public MoveFileTool(SystemActions actions, IReadOnlyList<string> writeRoots)
    {
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
        ArgumentNullException.ThrowIfNull(writeRoots);
        Descriptor = new(
            Name: "move_file",
            Description:
                "Use this when the user asks to move a file somewhere else — e.g. \"move this into the Archive " +
                "folder\", \"put this in Documents\". Moves a file from source to destination, both absolute " +
                "paths inside your allowed folders, creating the destination folder as needed; it will not " +
                "overwrite an existing destination. Reversible (move it back), so it is not confirmed.",
            InputSchema: ActionToolJson.Schema("""
                {
                  "type": "object",
                  "properties": {
                    "source": { "type": "string", "description": "Absolute file path to move from, inside your allowed folders." },
                    "destination": { "type": "string", "description": "Absolute path to move to, inside your allowed folders." }
                  },
                  "required": ["source", "destination"]
                }
                """),
            Tier: ToolTier.SystemCall,
            Scope: ActionToolJson.FsScope(requiresConfirmation: false, writeRoots));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string source = ActionToolJson.ReqString(input, "source");
            string destination = ActionToolJson.ReqString(input, "destination");
            FileActionResult r = _actions.MoveFile(source, destination);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"move_file failed: {ex.Message}"));
        }
    }
}

/// <summary>Renames a file in place inside the granted write roots. NO-CONFIRM. Fields: <c>path</c> + <c>newName</c>.</summary>
[SupportedOSPlatform("windows")]
public sealed class RenameFileTool : ITool
{
    private readonly SystemActions _actions;
    public RenameFileTool(SystemActions actions, IReadOnlyList<string> writeRoots)
    {
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
        ArgumentNullException.ThrowIfNull(writeRoots);
        Descriptor = new(
            Name: "rename_file",
            Description:
                "Use this when the user asks to rename a file — e.g. \"rename this to final.docx\", \"call it " +
                "budget-2026\". Renames a file (in its current folder, inside your allowed folders) to a new bare " +
                "file name; it will not overwrite an existing sibling. Reversible (rename it back), so it is not " +
                "confirmed.",
            InputSchema: ActionToolJson.Schema("""
                {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "description": "Absolute path of the file to rename, inside your allowed folders." },
                    "newName": { "type": "string", "description": "New bare file name (no path separators)." }
                  },
                  "required": ["path", "newName"]
                }
                """),
            Tier: ToolTier.SystemCall,
            Scope: ActionToolJson.FsScope(requiresConfirmation: false, writeRoots));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string path = ActionToolJson.ReqString(input, "path");
            string newName = ActionToolJson.ReqString(input, "newName");
            FileActionResult r = _actions.RenameFile(path, newName);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"rename_file failed: {ex.Message}"));
        }
    }
}

/// <summary>Sends a file/directory to the Recycle Bin. CONFIRM (irreversible-ish). Field: <c>path</c>.</summary>
[SupportedOSPlatform("windows")]
public sealed class DeleteFileTool : ITool, IConfirmationDetailProvider
{
    private readonly SystemActions _actions;
    public DeleteFileTool(SystemActions actions, IReadOnlyList<string> writeRoots)
    {
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
        ArgumentNullException.ThrowIfNull(writeRoots);
        Descriptor = new(
            Name: "delete_file",
            Description:
                "Use this when the user asks to delete or remove a file or folder — e.g. \"delete this file\", " +
                "\"get rid of these old downloads\", \"throw this in the trash\". Sends an absolute path inside " +
                "your allowed folders to the Windows Recycle Bin (recoverable — never a permanent erase). " +
                "Removing an item is what the user is least able to undo casually, so it is confirmed.",
            InputSchema: ActionToolJson.Schema("""
                {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "description": "Absolute path of the file or folder to delete, inside your allowed folders." }
                  },
                  "required": ["path"]
                }
                """),
            Tier: ToolTier.SystemCall,
            Scope: ActionToolJson.FsScope(requiresConfirmation: true, writeRoots));
    }

    public ToolDescriptor Descriptor { get; }

    /// <summary>
    /// W5 informed confirmations: names the EXACT target AND — surfacing the tool's own restore handle —
    /// states plainly that this is a Recycle Bin send (recoverable), not a permanent erase, so the human
    /// knows the actual blast radius before approving. Names whether the target is a file or a folder when
    /// resolvable; falls back to "item" on doubt rather than guessing wrong.
    /// </summary>
    public Task<string?> DescribeConfirmationAsync(JsonElement input, CancellationToken ct = default)
    {
        string? path = ActionToolJson.OptString(input, "path");
        if (string.IsNullOrWhiteSpace(path))
            return Task.FromResult<string?>(null);

        string kind = "item";
        try
        {
            string full = Path.GetFullPath(path);
            if (Directory.Exists(full)) kind = "folder";
            else if (File.Exists(full)) kind = "file";
        }
        catch { /* unresolvable path — the scope gate rejects it before ExecuteAsync anyway */ }

        return Task.FromResult<string?>(
            $"This sends the {kind} at '{path}' to the Windows Recycle Bin NOW. It is recoverable — restore " +
            "it from the Recycle Bin if this was a mistake — but it will disappear from its current location " +
            "immediately.");
    }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string path = ActionToolJson.ReqString(input, "path");
            FileActionResult r = _actions.DeleteToRecycleBin(path);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"delete_file failed: {ex.Message}"));
        }
    }
}

/// <summary>
/// W5 receipts: restores the SINGLE most-recent approved <c>write_file</c> overwrite from its backup (or, for
/// a write that created a brand-new file, undoes it by sending that file to the Recycle Bin). NO-CONFIRM: an
/// explicit undo request from the user IS the authorization, and it only ever reverses a PRIOR gated write —
/// it never widens scope (see <see cref="SystemActions.UndoLastFileWrite"/>). No fields: it always targets the
/// single stored receipt, never a model-supplied path.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UndoLastFileWriteTool : ITool
{
    private readonly SystemActions _actions;
    public UndoLastFileWriteTool(SystemActions actions, IReadOnlyList<string> writeRoots)
    {
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
        ArgumentNullException.ThrowIfNull(writeRoots);
        Descriptor = new(
            Name: "undo_last_file_write",
            Description:
                "Use this when the user asks to undo, revert, or roll back the file you just wrote — e.g. " +
                "\"undo that\", \"put the old content back\", \"that wasn't right, restore it\". Reverses the " +
                "SINGLE most recent write_file call: if it overwrote an existing file, restores the file's " +
                "content from before that write; if it created a brand-new file, sends that file to the " +
                "Recycle Bin (recoverable). Only ever affects that one, already-approved write — never a " +
                "different file or a different tool's action. Fails if there is nothing recent to undo, or the " +
                "backup is no longer on disk.",
            InputSchema: ActionToolJson.Schema("""{ "type": "object", "properties": {} }"""),
            Tier: ToolTier.SystemCall,
            Scope: ActionToolJson.FsScope(requiresConfirmation: false, writeRoots));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            FileActionResult r = _actions.UndoLastFileWrite();
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"undo_last_file_write failed: {ex.Message}"));
        }
    }
}

// ── APP tools ───────────────────────────────────────────────────────────────

/// <summary>Launches an application by path or name (idempotent: focuses if already running). NO-CONFIRM. No filesystem scope.</summary>
[SupportedOSPlatform("windows")]
public sealed class LaunchAppTool : ITool, IConditionalConfirmation
{
    private readonly SystemActions _actions;
    public LaunchAppTool(SystemActions actions) => _actions = actions ?? throw new ArgumentNullException(nameof(actions));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "launch_app",
        Description:
            "Use this when the user asks to open or start a program — e.g. \"open Notepad\", \"launch " +
            "Spotify\", \"start Chrome\". Launches an application by name or full path (optionally with " +
            "command-line arguments). If the app is already running it is brought to the foreground instead " +
            "of starting a second copy. Opening an app by name is silent; launching with arguments, by full " +
            "path, or a script host/interpreter asks the user to confirm first (it can run arbitrary code).",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "app": { "type": "string", "description": "Application name or full path to launch." },
                "args": { "type": "string", "description": "Optional command-line arguments." }
              },
              "required": ["app"]
            }
            """),
        Tier: ToolTier.SystemCall,
        // Static flag stays FALSE: IConditionalConfirmation decides per-invocation. A bare app name
        // ("notepad", "spotify") is silent; anything that can carry a code payload confirms.
        Scope: ActionToolJson.BareScope(requiresConfirmation: false));

    // ── §12 CRITICAL FIX (security review 2026-06-10) ───────────────────────────────────────────────
    // launch_app(app, args) runs Process.Start with model-supplied FileName+Arguments. Left unconfirmed
    // it was unconfined arbitrary code execution that bypassed the run_powershell approval gate
    // (e.g. launch_app("powershell.exe","-Command <payload>") from injection-laundered untrusted text).
    // We now CONFIRM whenever the launch could execute a payload: any args, a path (not a bare name),
    // a script host / interpreter, or a runnable-script extension. Bare-name app opens stay silent.
    private static readonly HashSet<string> _interpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "pwsh", "cmd", "command", "wscript", "cscript", "mshta", "rundll32", "regsvr32",
        "msiexec", "installutil", "regasm", "regsvcs", "bash", "sh", "wsl", "python", "python3", "py",
        "node", "deno", "perl", "ruby", "php", "java", "javaw", "dotnet", "conhost", "explorer",
    };
    private static readonly HashSet<string> _riskyExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".scr",
        ".msi", ".com", ".pif", ".cpl", ".jar", ".reg",
    };

    /// <summary>
    /// Pure confirmation predicate (testable): a launch needs the human-in-the-loop dialog when it
    /// could run arbitrary code. Fails TOWARD confirming on any doubt, per the interface contract.
    /// </summary>
    internal static bool NeedsConfirmation(string? app, string? args)
    {
        if (string.IsNullOrWhiteSpace(app)) return true;            // malformed → confirm
        if (!string.IsNullOrWhiteSpace(args)) return true;          // args are THE payload vector
        string a = app.Trim().Trim('"');
        if (a.IndexOfAny(new[] { '/', '\\' }) >= 0) return true;    // a path, not a bare app name
        try
        {
            string ext = Path.GetExtension(a);
            if (ext.Length > 0 && _riskyExt.Contains(ext)) return true;
            string stem = Path.GetFileNameWithoutExtension(a);
            if (_interpreters.Contains(stem)) return true;          // "powershell", "cmd", … by name
        }
        catch { return true; }                                      // unparseable → confirm
        return false;                                               // bare benign app name → silent
    }

    public Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default) =>
        Task.FromResult(NeedsConfirmation(
            ActionToolJson.OptString(input, "app"), ActionToolJson.OptString(input, "args")));

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string app = ActionToolJson.ReqString(input, "app");
            string? args = ActionToolJson.OptString(input, "args");
            LaunchResult r = _actions.LaunchApp(app, args);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"launch_app failed: {ex.Message}"));
        }
    }
}

/// <summary>Closes an application by pid or name. CONFIRM. No filesystem scope.</summary>
[SupportedOSPlatform("windows")]
public sealed class CloseAppTool : ITool
{
    private readonly SystemActions _actions;
    public CloseAppTool(SystemActions actions) => _actions = actions ?? throw new ArgumentNullException(nameof(actions));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "close_app",
        Description:
            "Use this when the user asks to close or quit a running program — e.g. \"close Spotify\", " +
            "\"quit Notepad\", \"kill the stuck app\". Identifies the app by process id or name, asks it to " +
            "close gracefully, then force-closes it if it does not. This stops a running program (unsaved " +
            "work may be lost), so it is confirmed.",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "process": { "type": "string", "description": "Process id (number) or process name to close." }
              },
              "required": ["process"]
            }
            """),
        Tier: ToolTier.SystemCall,
        Scope: ActionToolJson.BareScope(requiresConfirmation: true));

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string target = ActionToolJson.ReqString(input, "process");
            CloseAppResult r = _actions.CloseApp(target);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"close_app failed: {ex.Message}"));
        }
    }
}

// ── WINDOW tools ──────────────────────────────────────────────────────────────

/// <summary>Brings a window to the foreground. NO-CONFIRM. No filesystem scope.</summary>
[SupportedOSPlatform("windows")]
public sealed class FocusWindowTool : ITool
{
    private readonly SystemActions _actions;
    public FocusWindowTool(SystemActions actions) => _actions = actions ?? throw new ArgumentNullException(nameof(actions));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "focus_window",
        Description:
            "Use this when the user asks to switch to or bring forward a window — e.g. \"switch to my " +
            "browser\", \"bring the Notepad window to the front\". Brings the window with the given handle " +
            "(from enumerate_windows) to the foreground. Benign, so it is not confirmed.",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "hwnd": { "type": "integer", "description": "Window handle from enumerate_windows." }
              },
              "required": ["hwnd"]
            }
            """),
        Tier: ToolTier.SystemCall,
        Scope: ActionToolJson.BareScope(requiresConfirmation: false));

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            long hwnd = ActionToolJson.ReqHwnd(input, "hwnd");
            WindowActionResult r = _actions.FocusWindow(hwnd);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"focus_window failed: {ex.Message}"));
        }
    }
}

/// <summary>Minimizes a window. NO-CONFIRM. No filesystem scope.</summary>
[SupportedOSPlatform("windows")]
public sealed class MinimizeWindowTool : ITool
{
    private readonly SystemActions _actions;
    public MinimizeWindowTool(SystemActions actions) => _actions = actions ?? throw new ArgumentNullException(nameof(actions));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "minimize_window",
        Description:
            "Use this when the user asks to minimize or hide a window — e.g. \"minimize this\", \"get this " +
            "out of the way\". Minimizes the window with the given handle (from enumerate_windows). Benign " +
            "and reversible, so it is not confirmed.",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "hwnd": { "type": "integer", "description": "Window handle from enumerate_windows." }
              },
              "required": ["hwnd"]
            }
            """),
        Tier: ToolTier.SystemCall,
        Scope: ActionToolJson.BareScope(requiresConfirmation: false));

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            long hwnd = ActionToolJson.ReqHwnd(input, "hwnd");
            WindowActionResult r = _actions.MinimizeWindow(hwnd);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"minimize_window failed: {ex.Message}"));
        }
    }
}

/// <summary>Maximizes a window. NO-CONFIRM. No filesystem scope.</summary>
[SupportedOSPlatform("windows")]
public sealed class MaximizeWindowTool : ITool
{
    private readonly SystemActions _actions;
    public MaximizeWindowTool(SystemActions actions) => _actions = actions ?? throw new ArgumentNullException(nameof(actions));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "maximize_window",
        Description:
            "Use this when the user asks to maximize or full-screen a window — e.g. \"maximize this\", " +
            "\"make the browser fill the screen\". Maximizes the window with the given handle (from " +
            "enumerate_windows). Benign and reversible, so it is not confirmed.",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "hwnd": { "type": "integer", "description": "Window handle from enumerate_windows." }
              },
              "required": ["hwnd"]
            }
            """),
        Tier: ToolTier.SystemCall,
        Scope: ActionToolJson.BareScope(requiresConfirmation: false));

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            long hwnd = ActionToolJson.ReqHwnd(input, "hwnd");
            WindowActionResult r = _actions.MaximizeWindow(hwnd);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"maximize_window failed: {ex.Message}"));
        }
    }
}

/// <summary>Asks a window to close (WM_CLOSE). CONFIRM. No filesystem scope.</summary>
[SupportedOSPlatform("windows")]
public sealed class CloseWindowTool : ITool
{
    private readonly SystemActions _actions;
    public CloseWindowTool(SystemActions actions) => _actions = actions ?? throw new ArgumentNullException(nameof(actions));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "close_window",
        Description:
            "Use this when the user asks to close a specific window — e.g. \"close this window\", \"close " +
            "the Notepad window\". Posts a close request (the same as clicking the title-bar X) to the " +
            "window with the given handle (from enumerate_windows); the app may prompt to save. This closes " +
            "a window (unsaved work may be lost), so it is confirmed.",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "hwnd": { "type": "integer", "description": "Window handle from enumerate_windows." }
              },
              "required": ["hwnd"]
            }
            """),
        Tier: ToolTier.SystemCall,
        Scope: ActionToolJson.BareScope(requiresConfirmation: true));

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            long hwnd = ActionToolJson.ReqHwnd(input, "hwnd");
            WindowActionResult r = _actions.CloseWindow(hwnd);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(r)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"close_window failed: {ex.Message}"));
        }
    }
}

// ── CLIPBOARD tool ────────────────────────────────────────────────────────────

/// <summary>Writes text to the system clipboard (STA). NO-CONFIRM. No filesystem scope.</summary>
[SupportedOSPlatform("windows")]
public sealed class WriteClipboardTool : ITool
{
    private readonly SystemActions _actions;
    public WriteClipboardTool(SystemActions actions) => _actions = actions ?? throw new ArgumentNullException(nameof(actions));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "write_clipboard",
        Description:
            "Use this when the user asks to copy something to their clipboard — e.g. \"copy this to my " +
            "clipboard\", \"put this text on the clipboard so I can paste it\". Replaces the clipboard's " +
            "contents with the given text. Benign and easily reversed by copying something else, so it is " +
            "not confirmed.",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "text": { "type": "string", "description": "Text to place on the clipboard." }
              },
              "required": ["text"]
            }
            """),
        Tier: ToolTier.SystemCall,
        Scope: ActionToolJson.BareScope(requiresConfirmation: false));

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string text = ActionToolJson.ReqStringAllowEmpty(input, "text");
            _actions.WriteClipboard(text);
            return Task.FromResult(ToolResult.Ok(toolUseId, ActionToolJson.Json(new { ok = true, length = text.Length })));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"write_clipboard failed: {ex.Message}"));
        }
    }
}

// ── Factory ───────────────────────────────────────────────────────────────────

/// <summary>
/// Builds all fourteen Tier-3 action tools over a shared <see cref="SystemActions"/> so the App
/// composition root can register them in one call, in a STABLE order for prompt-cache stability.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ActionToolFactory
{
    /// <param name="writeRoots">
    /// The directories every filesystem tool may read/create/modify/delete within (its declared
    /// <see cref="CapabilityScope.FsRead"/> = <see cref="CapabilityScope.FsWrite"/>). The enforcer rejects
    /// any target resolving outside these roots before the tool runs. App/window/clipboard tools take no
    /// filesystem scope and ignore this.
    /// </param>
    public static IReadOnlyList<ITool> CreateAll(SystemActions actions, IReadOnlyList<string> writeRoots)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(writeRoots);
        return new ITool[]
        {
            // FILE (scope-confined to writeRoots)
            new WriteFileTool(actions, writeRoots),
            new CreateDirectoryTool(actions, writeRoots),
            new CopyFileTool(actions, writeRoots),
            new MoveFileTool(actions, writeRoots),
            new RenameFileTool(actions, writeRoots),
            new DeleteFileTool(actions, writeRoots),
            // APP
            new LaunchAppTool(actions),
            new CloseAppTool(actions),
            // WINDOW
            new FocusWindowTool(actions),
            new MinimizeWindowTool(actions),
            new MaximizeWindowTool(actions),
            new CloseWindowTool(actions),
            // CLIPBOARD
            new WriteClipboardTool(actions),
            // W5 receipts — appended LAST (prompt-cache order: a brand-new tool goes after every previously-
            // stable position in this factory's own block, not interspersed among the thirteen above).
            new UndoLastFileWriteTool(actions, writeRoots),
        };
    }
}
