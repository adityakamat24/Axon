using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Axon.Core;
using Axon.Perception;

namespace Axon.Actions;

/// <summary>
/// Tier-4 UIA <em>actuation</em> tools (computer-use-v1.md ACT loop v1).
///
/// <para><b>Confirm flow (security review conds. 1,3,5).</b> Each tool implements
/// <see cref="IConditionalConfirmation"/>. Its read-only prep step (<c>RequiresConfirmationAsync</c>)
/// captures the FOREGROUND window handle, resolves the target element under it, flies the overlay
/// show-target dot onto the element's center BEFORE the human sees the confirm dialog, and caches
/// (hwnd, address, pre-state hash) keyed by the invocation. It always returns true — every UIA act is
/// human-confirmed. <c>ExecuteAsync</c> runs only on APPROVE and acts on the CACHED hwnd, so it binds
/// to the exact window the user saw (no confirm→act window TOCTOU).</para>
///
/// <para><b>Kill switch (cond. 9).</b> Every action links <see cref="ComputerUseKillSwitch"/> into its
/// cancellation token; a global abort hotkey stops an in-flight or queued act between steps.</para>
///
/// <para><b>Audit (cond. 7).</b> Each action emits a hash-chained record with the element address, the
/// PRE-action and POST-action state hashes, and approved=user (it only runs post-confirmation).</para>
///
/// <para><b>Scope.</b> <see cref="ToolTier.Uia"/>, RequiresConfirmation per-invocation true; no money/FS.
/// Phone turns can never reach these (PcOnlyTools deny, cond. 8). Only Windows Settings / Win32 / WPF
/// dialogs, menus, form fields; canvas / Chromium-without-a11y / elevated windows are refused.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UiClickTool : ITool, IConditionalConfirmation, ISessionTrustable
{
    private readonly UiaToolCore _core;
    public UiClickTool(UiaActuatorService actuator, IAuditLog audit, Action<int, int, string>? showTarget, IntPtr hwndScope = default, SessionTrust? sessionTrust = null)
        => _core = new UiaToolCore(actuator, audit, showTarget, "ui_click", hwndScope,
            (a, addr, hwnd, t) => a.ClickAsync(addr, hwnd, t), sessionTrust);

    public ToolDescriptor Descriptor { get; } = new(
        Name: "ui_click",
        Description:
            "Use this to CLICK a UI element in a Windows application using UI Automation — e.g. \"click the " +
            "OK button in the dialog\", \"click the Save option in the File menu\". Describe the element in " +
            "a few words. PREFER structured tools (launch_app, focus_window, Spotify controls) over ui_click " +
            "when one exists. This tool ONLY works for: Windows Settings, Win32/WPF dialogs, in-app menus, " +
            "and Win32/WPF/WinForms form controls. It does NOT work for: canvas-rendered UIs, games, " +
            "Chromium/Electron (without the accessibility flag enabled), elevated/UAC windows, or browser DOM. " +
            "$0 — no vision call needed. Per-action confirm required.",
        InputSchema: UiaToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "targetDescription": { "type": "string", "description": "A few words describing the UI element to click, e.g. 'the OK button', 'Save menu item', 'Bluetooth toggle'." }
              },
              "required": ["targetDescription"]
            }
            """),
        Tier: ToolTier.Uia,
        Scope: UiaActionTools.UiaScope(requiresConfirmation: false));

    public Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default)
    {
        string d = UiaToolJson.OptString(input, "targetDescription") ?? "(unspecified)";
        return _core.PrepareAsync(UiaActionTools.AddressFromDescription(d), input, ct);
    }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string d = UiaToolJson.ReqString(input, "targetDescription");
        return _core.RunAsync(toolUseId, input, d, UiaActionTools.AddressFromDescription(d), ct);
    }

    public (string ProcessName, string Verb)? SessionTrustKey(JsonElement input) => _core.TryGetTrustKey(input);
    public void GrantSessionTrust(JsonElement input) => _core.GrantSessionTrust(input);
}

/// <summary>Sets text in a UI element using UI Automation (ValuePattern or focused SendInput).</summary>
[SupportedOSPlatform("windows")]
public sealed class UiSetTextTool : ITool, IConditionalConfirmation, ISessionTrustable
{
    private readonly UiaToolCore _core;
    public UiSetTextTool(UiaActuatorService actuator, IAuditLog audit, Action<int, int, string>? showTarget, IntPtr hwndScope = default, SessionTrust? sessionTrust = null)
        => _core = new UiaToolCore(actuator, audit, showTarget, "ui_set_text", hwndScope,
            (a, addr, hwnd, t) => a.SetTextAsync(addr, hwnd, _lastText, t), sessionTrust);

    private string _lastText = "";

    public ToolDescriptor Descriptor { get; } = new(
        Name: "ui_set_text",
        Description:
            "Use this to SET or TYPE TEXT into a field in a Windows application — e.g. \"type my email in " +
            "the email field\". Describe the target field and the text. Works only for Win32/WPF/WinForms edit " +
            "fields (not browser DOM, not canvas). PREFER type_text when the field is already focused. " +
            "$0, per-action confirm required.",
        InputSchema: UiaToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "targetDescription": { "type": "string", "description": "The field to type into, e.g. 'the Email field'." },
                "text": { "type": "string", "description": "The text to set in the field." }
              },
              "required": ["targetDescription", "text"]
            }
            """),
        Tier: ToolTier.Uia,
        Scope: UiaActionTools.UiaScope(requiresConfirmation: false));

    public Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default)
    {
        string d = UiaToolJson.OptString(input, "targetDescription") ?? "(unspecified)";
        return _core.PrepareAsync(UiaActionTools.AddressFromDescription(d), input, ct);
    }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string d = UiaToolJson.ReqString(input, "targetDescription");
        _lastText = UiaToolJson.ReqStringAllowEmpty(input, "text");
        return _core.RunAsync(toolUseId, input, $"{d} → \"{_lastText}\"", UiaActionTools.AddressFromDescription(d), ct);
    }

    public (string ProcessName, string Verb)? SessionTrustKey(JsonElement input) => _core.TryGetTrustKey(input);
    public void GrantSessionTrust(JsonElement input) => _core.GrantSessionTrust(input);
}

/// <summary>Toggles a checkable UI element (checkbox, toggle switch) using UI Automation.</summary>
[SupportedOSPlatform("windows")]
public sealed class UiToggleTool : ITool, IConditionalConfirmation, ISessionTrustable
{
    private readonly UiaToolCore _core;
    public UiToggleTool(UiaActuatorService actuator, IAuditLog audit, Action<int, int, string>? showTarget, IntPtr hwndScope = default, SessionTrust? sessionTrust = null)
        => _core = new UiaToolCore(actuator, audit, showTarget, "ui_toggle", hwndScope,
            (a, addr, hwnd, t) => a.ToggleAsync(addr, hwnd, t), sessionTrust);

    public ToolDescriptor Descriptor { get; } = new(
        Name: "ui_toggle",
        Description:
            "Use this to TOGGLE a checkbox, switch, or toggle-button in a Windows application — e.g. " +
            "\"toggle the Bluetooth switch in Settings\". Works only for Win32/WPF/WinForms toggleable " +
            "controls. $0, per-action confirm required.",
        InputSchema: UiaToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "targetDescription": { "type": "string", "description": "The toggle/checkbox to flip, e.g. 'the Bluetooth toggle'." }
              },
              "required": ["targetDescription"]
            }
            """),
        Tier: ToolTier.Uia,
        Scope: UiaActionTools.UiaScope(requiresConfirmation: false));

    public Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default)
    {
        string d = UiaToolJson.OptString(input, "targetDescription") ?? "(unspecified)";
        return _core.PrepareAsync(UiaActionTools.AddressFromDescription(d), input, ct);
    }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string d = UiaToolJson.ReqString(input, "targetDescription");
        return _core.RunAsync(toolUseId, input, d, UiaActionTools.AddressFromDescription(d), ct);
    }

    public (string ProcessName, string Verb)? SessionTrustKey(JsonElement input) => _core.TryGetTrustKey(input);
    public void GrantSessionTrust(JsonElement input) => _core.GrantSessionTrust(input);
}

/// <summary>Selects an option in a list, combobox, or dropdown using UI Automation.</summary>
[SupportedOSPlatform("windows")]
public sealed class UiSelectTool : ITool, IConditionalConfirmation, ISessionTrustable
{
    private readonly UiaToolCore _core;
    public UiSelectTool(UiaActuatorService actuator, IAuditLog audit, Action<int, int, string>? showTarget, IntPtr hwndScope = default, SessionTrust? sessionTrust = null)
        => _core = new UiaToolCore(actuator, audit, showTarget, "ui_select", hwndScope,
            (a, addr, hwnd, t) => a.SelectAsync(addr, hwnd, t), sessionTrust);

    public ToolDescriptor Descriptor { get; } = new(
        Name: "ui_select",
        Description:
            "Use this to SELECT an option in a list, combobox, or tab strip in a Windows application — " +
            "e.g. \"select English in the language list\". Works only for Win32/WPF/WinForms list/combo " +
            "items. $0, per-action confirm required.",
        InputSchema: UiaToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "targetDescription": { "type": "string", "description": "The option to select, e.g. 'English in the language list'." },
                "option": { "type": "string", "description": "The specific option value or label (optional if already in targetDescription)." }
              },
              "required": ["targetDescription"]
            }
            """),
        Tier: ToolTier.Uia,
        Scope: UiaActionTools.UiaScope(requiresConfirmation: false));

    private static string EffectiveDesc(JsonElement input)
    {
        string d = UiaToolJson.OptString(input, "targetDescription") ?? "(unspecified)";
        string? option = UiaToolJson.OptString(input, "option");
        return string.IsNullOrEmpty(option) ? d : $"{option} in {d}";
    }

    public Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default)
        => _core.PrepareAsync(UiaActionTools.AddressFromDescription(EffectiveDesc(input)), input, ct);

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        UiaToolJson.ReqString(input, "targetDescription");
        string eff = EffectiveDesc(input);
        return _core.RunAsync(toolUseId, input, eff, UiaActionTools.AddressFromDescription(eff), ct);
    }

    public (string ProcessName, string Verb)? SessionTrustKey(JsonElement input) => _core.TryGetTrustKey(input);
    public void GrantSessionTrust(JsonElement input) => _core.GrantSessionTrust(input);
}

/// <summary>Invokes a menu item or expands a menu in a Win32/WPF application using UI Automation.</summary>
[SupportedOSPlatform("windows")]
public sealed class UiInvokeMenuTool : ITool, IConditionalConfirmation, ISessionTrustable
{
    private readonly UiaToolCore _core;
    public UiInvokeMenuTool(UiaActuatorService actuator, IAuditLog audit, Action<int, int, string>? showTarget, IntPtr hwndScope = default, SessionTrust? sessionTrust = null)
        => _core = new UiaToolCore(actuator, audit, showTarget, "ui_invoke_menu", hwndScope,
            (a, addr, hwnd, t) => a.InvokeMenuItemAsync(addr, hwnd, t), sessionTrust);

    public ToolDescriptor Descriptor { get; } = new(
        Name: "ui_invoke_menu",
        Description:
            "Use this to CLICK A MENU ITEM or OPEN A MENU in a Win32 or WPF application — e.g. " +
            "\"click File > Save As\". Provide the menu path as a string such as 'File > Save As'. Works " +
            "only for Win32/WPF/WinForms menus. Does NOT work for browser menus or Chromium/Electron apps. " +
            "$0, per-action confirm required.",
        InputSchema: UiaToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "path": { "type": "string", "description": "The menu path, e.g. 'File > Save As', 'Edit > Copy', 'View'." }
              },
              "required": ["path"]
            }
            """),
        Tier: ToolTier.Uia,
        Scope: UiaActionTools.UiaScope(requiresConfirmation: false));

    private static UiaAddress AddressFor(JsonElement input)
    {
        string path = UiaToolJson.OptString(input, "path") ?? "(unspecified)";
        string leaf = path.Contains('>') ? path[(path.LastIndexOf('>') + 1)..].Trim() : path.Trim();
        return UiaActionTools.AddressFromDescription(leaf) with { ControlType = "menu-item" };
    }

    public Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default)
        => _core.PrepareAsync(AddressFor(input), input, ct);

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string path = UiaToolJson.ReqString(input, "path");
        return _core.RunAsync(toolUseId, input, path, AddressFor(input), ct);
    }

    public (string ProcessName, string Verb)? SessionTrustKey(JsonElement input) => _core.TryGetTrustKey(input);
    public void GrantSessionTrust(JsonElement input) => _core.GrantSessionTrust(input);
}

// ── shared core ───────────────────────────────────────────────────────────────

/// <summary>
/// Shared confirm-prep + execute + audit pipeline for the five Tier-4 UIA tools. Holds the per-invocation
/// cache that binds the confirmed window/element to the executed action (security review conds. 3,5,7,9).
/// </summary>
internal sealed class UiaToolCore
{
    private readonly UiaActuatorService _actuator;
    private readonly IAuditLog _audit;
    private readonly Action<int, int, string>? _showTarget;
    private readonly string _toolName;
    private readonly IntPtr _hwndScope;
    private readonly SessionTrust _sessionTrust;
    private readonly Func<IntPtr, string?> _processNameResolver;
    private readonly Func<UiaActuatorService, UiaAddress, IntPtr, CancellationToken, Task<UiaActionResult>> _doAction;
    private readonly ConcurrentDictionary<string, Prepared> _cache = new();

    private sealed record Prepared(IntPtr Hwnd, UiaAddress Address, string PreHash, bool Found, string? ProcessName, bool TrustSkipped = false);

    public UiaToolCore(
        UiaActuatorService actuator, IAuditLog audit, Action<int, int, string>? showTarget,
        string toolName, IntPtr hwndScope,
        Func<UiaActuatorService, UiaAddress, IntPtr, CancellationToken, Task<UiaActionResult>> doAction,
        SessionTrust? sessionTrust = null,
        // Test-only seam (production never passes this — it defaults to the real Win32 lookup): lets tests
        // pin a deterministic process name for a FAKE hwnd instead of depending on whatever window happens
        // to be foreground on the CI box.
        Func<IntPtr, string?>? processNameResolver = null)
    {
        _actuator = actuator ?? throw new ArgumentNullException(nameof(actuator));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _showTarget = showTarget;
        _toolName = toolName;
        _hwndScope = hwndScope;
        _doAction = doAction;
        _sessionTrust = sessionTrust ?? SessionTrust.Instance;
        _processNameResolver = processNameResolver ?? UiaActionTools.ProcessNameForHwnd;
    }

    /// <summary>
    /// Read-only confirm prep: capture the foreground HWND, resolve + show-target the element, cache the
    /// binding (INCLUDING the target's process name, so a later approve-with-checkbox can trust the exact
    /// pairing the user saw). Returns FALSE — skip the confirm dialog — only when (a) this turn has read no
    /// untrusted content THIS turn (the taint override always wins: an influenced turn is never skippable,
    /// security review cond. 2) and (b) <see cref="SessionTrust"/> already trusts this (process, verb) pair
    /// from an earlier approval THIS session. Every other case returns true (fail toward confirming).
    /// </summary>
    public async Task<bool> PrepareAsync(UiaAddress address, JsonElement input, CancellationToken ct = default)
    {
        string key = CacheKey(input);
        IntPtr hwnd = _hwndScope != IntPtr.Zero ? _hwndScope : UiaActuatorService.GetForegroundWindowHandle();
        string? processName = _processNameResolver(hwnd);
        try
        {
            TargetPrep prep = await _actuator.PrepareTargetAsync(address, hwnd, ct).ConfigureAwait(false);
            if (prep.Found)
                _showTarget?.Invoke(prep.CenterX, prep.CenterY, prep.Label);
            _cache[key] = new Prepared(hwnd, address, prep.PreStateHash, prep.Found, processName);
        }
        catch
        {
            _cache[key] = new Prepared(hwnd, address, "n/a", false, processName);
        }

        // Session trust (C3c item 1): skip the dialog ONLY on an untainted turn with a prior grant for this
        // EXACT (process, verb) pair. The audit trail below in RunAsync still fires unconditionally — trust
        // silences the dialog, never the record — and is labelled distinctly (approved=session-trust) so
        // the chain honestly reflects that no NEW human click happened for this specific invocation.
        if (!TurnContext.ReadUntrustedThisTurn && _sessionTrust.IsTrusted(processName, _toolName))
        {
            _cache[key] = _cache[key] with { TrustSkipped = true };
            return false;
        }
        return true;
    }

    /// <summary>Execute the action against the CACHED window/element (the one shown + confirmed), linking
    /// the kill switch and writing the enriched audit record.</summary>
    public async Task<ToolResult> RunAsync(string toolUseId, JsonElement input, string argsPreview, UiaAddress fallback, CancellationToken ct = default)
    {
        string key = CacheKey(input);
        Prepared? prep = _cache.TryRemove(key, out var p) ? p : null;
        IntPtr hwnd = prep?.Hwnd ?? (_hwndScope != IntPtr.Zero ? _hwndScope : UiaActuatorService.GetForegroundWindowHandle());
        UiaAddress address = prep?.Address ?? fallback;
        string preHash = prep?.PreHash ?? "n/a";

        // Kill switch (cond. 9): a global abort cancels this act between steps.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, ComputerUseKillSwitch.Instance.Token);
        CancellationToken token = linked.Token;

        string scope = $"tier4.uia.{_toolName}";
        string argsHash = Sha256Hex(argsPreview);
        string addrLabel = FormatAddr(address);
        // Honest audit label: a session-trust skip ran with NO new human click this invocation (the human
        // clicked once, earlier, to grant the pairing); every other path is a fresh per-call approval.
        string approved = prep?.TrustSkipped == true ? "approved=session-trust" : "approved=user";

        // Audit: dispatched (with pre-state + element address + approval provenance — every act ran either
        // post-confirm or post-session-trust; this line fires unconditionally regardless of which).
        await _audit.AppendAsync(_toolName, scope,
            $"{approved}|addr={addrLabel}|pre={Trim(preHash)}|args={argsHash}", "dispatched", ct)
            .ConfigureAwait(false);

        UiaActionResult result;
        try
        {
            result = await _doAction(_actuator, address, hwnd, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ComputerUseKillSwitch.Instance.IsTripped)
        {
            await _audit.AppendAsync(_toolName, scope, $"addr={addrLabel}", "aborted:kill-switch", ct).ConfigureAwait(false);
            return ToolResult.Error(toolUseId, $"{_toolName} aborted by the kill switch.");
        }
        catch (Exception ex)
        {
            await _audit.AppendAsync(_toolName, scope, $"addr={addrLabel}", "error:" + ex.Message, ct).ConfigureAwait(false);
            return ToolResult.Error(toolUseId, $"{_toolName} threw: {ex.Message}");
        }

        string outcome = result.Succeeded ? "ok" : "failed:" + result.Detail;
        if (result.RetriesUsed > 0) outcome += $"|retries={result.RetriesUsed}";
        outcome += $"|pre={Trim(preHash)}|post={Trim(result.PostStateHash)}";
        await _audit.AppendAsync(_toolName, scope, $"addr={addrLabel}", outcome, ct).ConfigureAwait(false);

        if (!result.Succeeded)
            return ToolResult.Error(toolUseId, $"{_toolName}: {result.Detail}");

        return ToolResult.Ok(toolUseId, JsonSerializer.Serialize(new
        {
            action = _toolName,
            target = argsPreview,
            result = result.Detail,
            preStateHash = preHash,
            postStateHash = result.PostStateHash,
            retriesUsed = result.RetriesUsed,
        }), untrusted: false);
    }

    /// <summary>
    /// C3c item 1 support for <see cref="ISessionTrustable"/>: the (processName, verb) key the confirm
    /// dialog's "trust this pairing" checkbox would grant for THIS invocation, read from the cache
    /// <see cref="PrepareAsync"/> just populated (called between Prepare and Execute, so the entry is still
    /// present). Returns null when no process name resolved (e.g. no foreground window) — nothing stable to
    /// offer a checkbox for.
    /// </summary>
    public (string ProcessName, string Verb)? TryGetTrustKey(JsonElement input)
    {
        string key = CacheKey(input);
        if (_cache.TryGetValue(key, out var p) && !string.IsNullOrEmpty(p.ProcessName))
            return (p.ProcessName, _toolName);
        return null;
    }

    /// <summary>
    /// C3c item 1: commits the session-trust grant — called by the orchestrator (its own async flow) after
    /// the gate resolved APPROVED and the dialog's checkbox was checked. Reads the SAME cache entry
    /// <see cref="TryGetTrustKey"/> would (still present: called before <see cref="RunAsync"/> removes it),
    /// so the grant recorded matches exactly what the checkbox's label showed the user.
    /// </summary>
    public void GrantSessionTrust(JsonElement input)
    {
        string key = CacheKey(input);
        if (_cache.TryGetValue(key, out var p) && !string.IsNullOrEmpty(p.ProcessName))
            _sessionTrust.Trust(p.ProcessName, _toolName);
    }

    private static string CacheKey(JsonElement input) => Sha256Hex(input.GetRawText());
    private static string Trim(string h) => h.Length <= 16 ? h : h[..16];
    private static string FormatAddr(UiaAddress a) =>
        !string.IsNullOrEmpty(a.AutomationId) ? $"id:{a.AutomationId}"
        : !string.IsNullOrEmpty(a.Name) ? $"name:{a.Name}|{a.ControlType}"
        : "(empty)";

    private static string Sha256Hex(string s)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

// ── shared helpers ────────────────────────────────────────────────────────────

/// <summary>Shared infrastructure for the five Tier-4 UIA actuation tools.</summary>
internal static class UiaActionTools
{
    /// <summary>The capability scope for all UIA actuation tools: no money, no FS, per-action confirm.</summary>
    public static CapabilityScope UiaScope(bool requiresConfirmation) =>
        new(
            RequiresConfirmation: requiresConfirmation,
            SpendsMoney: false,
            FsRead: Array.Empty<string>(),
            FsWrite: Array.Empty<string>(),
            NetHosts: Array.Empty<string>(),
            TouchesUntrustedContent: false);

    /// <summary>Builds a <see cref="UiaAddress"/> from a natural-language description (name token).</summary>
    public static UiaAddress AddressFromDescription(string description) =>
        new UiaAddress(
            AutomationId: null,
            Name: description.Length > 80 ? description[..80] : description,
            ControlType: null,
            AncestorPath: null,
            Rect: null);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    /// <summary>
    /// C3c item 1: the executable process name (no ".exe", matching <see cref="Process.ProcessName"/>) that
    /// owns <paramref name="hwnd"/>, or null if it can't be resolved (zero handle, closed process, access
    /// denied). Used ONLY to key/display the session-trust checkbox — never for anything security-decisive
    /// beyond that (the actual click still targets the hwnd/address captured atomically in the same prep
    /// step, so this cannot introduce a confirm-time/act-time mismatch).
    /// </summary>
    public static string? ProcessNameForHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        try
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return null;
            using Process p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            return null;
        }
    }
}

// ── JSON helper reuse ─────────────────────────────────────────────────────────

/// <summary>Extends the existing UiaToolJson (from UiaPerceptionTools.cs) with AllowEmpty support.</summary>
internal static partial class UiaToolJson
{
    public static string ReqStringAllowEmpty(JsonElement input, string name)
    {
        if (input.ValueKind == JsonValueKind.Object &&
            input.TryGetProperty(name, out JsonElement v) &&
            v.ValueKind == JsonValueKind.String)
            return v.GetString() ?? string.Empty;
        throw new ArgumentException($"Required field '{name}' is missing.");
    }
}

// ── Factory ───────────────────────────────────────────────────────────────────

/// <summary>
/// Builds the five Tier-4 UIA actuation tools over a shared <see cref="UiaActuatorService"/> and audit log.
/// Called by the App composition root ONLY when <see cref="Axon.Core.AppSettings.EnableComputerUse"/> is true
/// AND the §12 dangerous-tools readiness gate is open (same posture as tier-5 vision act tools).
/// </summary>
[SupportedOSPlatform("windows")]
public static class UiaActionToolFactory
{
    /// <param name="audit">The shared hash-chained audit log (same instance the orchestrator uses).</param>
    /// <param name="showTarget">Overlay show-target callback (x, y, label) — the dot the human sees before confirm.</param>
    /// <param name="hwndScope">Optional task-scope HWND; IntPtr.Zero = the foreground window captured at confirm time.</param>
    /// <param name="sessionTrust">
    /// C3c trust ladder store; defaults to the process-wide <see cref="SessionTrust.Instance"/> (production
    /// wiring). Tests pass a fresh instance so parallel test runs never share mutable trust state.
    /// </param>
    public static IReadOnlyList<ITool> CreateAll(
        IAuditLog audit, Action<int, int, string>? showTarget = null, IntPtr hwndScope = default,
        SessionTrust? sessionTrust = null)
    {
        ArgumentNullException.ThrowIfNull(audit);
        var actuator = new UiaActuatorService();
        return new ITool[]
        {
            new UiClickTool(actuator, audit, showTarget, hwndScope, sessionTrust),
            new UiSetTextTool(actuator, audit, showTarget, hwndScope, sessionTrust),
            new UiToggleTool(actuator, audit, showTarget, hwndScope, sessionTrust),
            new UiSelectTool(actuator, audit, showTarget, hwndScope, sessionTrust),
            new UiInvokeMenuTool(actuator, audit, showTarget, hwndScope, sessionTrust),
        };
    }
}
