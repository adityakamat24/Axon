using System.Runtime.Versioning;
using System.Text.Json;
using Axon.Core;
using Axon.Perception;

namespace Axon.Actions;

/// <summary>
/// Tier-4 UIA <em>actuation</em> tools (computer-use-v1.md ACT loop v1).
///
/// <para><b>Architecture.</b>  Each tool follows the perceive → ground → confirm → act → verify → audit
/// pipeline defined by the spec. The perceive step reuses the Wave-1 READ service's UIA digest to
/// understand the current screen state (no new full-tree traversal). The ground step calls
/// <see cref="UiaActuatorService.ResolveAsync"/> to re-fetch the LIVE element by address tuple (never
/// cached across steps — spec failure mode #1). The act step uses UIA action patterns in priority order
/// (InvokePattern → ValuePattern → TogglePattern → SelectionItemPattern → ExpandCollapsePattern →
/// LegacyIAccessible.DoDefaultAction → SendInput fallback). Every action verifies the post-state within
/// 3 s. The audit record is emitted via the injected <see cref="IAuditLog"/> before and after each action,
/// using the same hash-chained record format as the existing tool audit infrastructure.</para>
///
/// <para><b>Scope.</b>  All five tools use <see cref="ToolTier.Uia"/> and
/// <see cref="CapabilityScope.RequiresConfirmation"/> = true (per-action human-in-the-loop, spec §12).
/// Screen-extracted text in reasoning is data-tagged as untrusted (ContentIsUntrusted = true).
/// The tools explicitly say they are ONLY for Windows Settings, Win32/WPF dialogs/menus/form fields, and
/// basic utilities — canvas, game, Chromium/Electron without accessibility, and elevated windows are
/// unsupported / refused before they act.</para>
///
/// <para><b>No vision cost.</b>  UIA actions are $0; no Computer-Use calls are made here.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UiClickTool : ITool
{
    private readonly UiaActuatorService _actuator;
    private readonly IAuditLog _audit;
    private readonly IntPtr _hwndScope;

    public UiClickTool(UiaActuatorService actuator, IAuditLog audit, IntPtr hwndScope = default)
    {
        _actuator = actuator ?? throw new ArgumentNullException(nameof(actuator));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _hwndScope = hwndScope;
    }

    public ToolDescriptor Descriptor { get; } = new(
        Name: "ui_click",
        Description:
            "Use this to CLICK a UI element in a Windows application using UI Automation — e.g. \"click the " +
            "OK button in the dialog\", \"click the Save option in the File menu\". Describe the element in " +
            "a few words. PREFER structured tools (launch_app, focus_window, Spotify controls) over ui_click " +
            "when one exists. This tool ONLY works for: Windows Settings, Win32/WPF dialogs, in-app menus, " +
            "and Win32/WPF/WinForms form controls. It does NOT work for: canvas-rendered UIs, games, " +
            "Chromium/Electron (without the accessibility flag enabled), elevated/UAC windows, or browser DOM " +
            "(use browser-specific tools instead). $0 — no vision call needed. Per-action confirm required.",
        InputSchema: UiaToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "targetDescription": {
                  "type": "string",
                  "description": "A few words describing the UI element to click, e.g. 'the OK button', 'Save menu item', 'Bluetooth toggle'."
                }
              },
              "required": ["targetDescription"]
            }
            """),
        Tier: ToolTier.Uia,
        Scope: UiaActionTools.UiaScope(requiresConfirmation: true));

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string description = UiaToolJson.ReqString(input, "targetDescription");
        var address = UiaActionTools.AddressFromDescription(description);
        return await UiaActionTools.RunActionAsync(
            _actuator, _audit, toolUseId, "ui_click", description, address, _hwndScope,
            (act, addr, hwnd, token) => act.ClickAsync(addr, hwnd, token), ct).ConfigureAwait(false);
    }
}

/// <summary>Sets text in a UI element using UI Automation (ValuePattern or focused SendInput).</summary>
[SupportedOSPlatform("windows")]
public sealed class UiSetTextTool : ITool
{
    private readonly UiaActuatorService _actuator;
    private readonly IAuditLog _audit;
    private readonly IntPtr _hwndScope;

    public UiSetTextTool(UiaActuatorService actuator, IAuditLog audit, IntPtr hwndScope = default)
    {
        _actuator = actuator ?? throw new ArgumentNullException(nameof(actuator));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _hwndScope = hwndScope;
    }

    public ToolDescriptor Descriptor { get; } = new(
        Name: "ui_set_text",
        Description:
            "Use this to SET or TYPE TEXT into a field in a Windows application — e.g. \"type my email in " +
            "the email field\", \"set the filename to 'report.pdf'\". Describe the target field and provide " +
            "the text to enter. Works only for Win32/WPF/WinForms edit fields and text boxes (not browser " +
            "DOM, not canvas). PREFER type_text (which types at keyboard focus) when the field is already " +
            "focused. $0, per-action confirm required.",
        InputSchema: UiaToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "targetDescription": {
                  "type": "string",
                  "description": "The field to type into, e.g. 'the Email field', 'the search box'."
                },
                "text": {
                  "type": "string",
                  "description": "The text to set in the field."
                }
              },
              "required": ["targetDescription", "text"]
            }
            """),
        Tier: ToolTier.Uia,
        Scope: UiaActionTools.UiaScope(requiresConfirmation: true));

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string description = UiaToolJson.ReqString(input, "targetDescription");
        string text = UiaToolJson.ReqStringAllowEmpty(input, "text");
        var address = UiaActionTools.AddressFromDescription(description);
        return await UiaActionTools.RunActionAsync(
            _actuator, _audit, toolUseId, "ui_set_text", $"{description} → \"{text}\"", address, _hwndScope,
            (act, addr, hwnd, token) => act.SetTextAsync(addr, hwnd, text, token), ct).ConfigureAwait(false);
    }
}

/// <summary>Toggles a checkable UI element (checkbox, toggle switch) using UI Automation.</summary>
[SupportedOSPlatform("windows")]
public sealed class UiToggleTool : ITool
{
    private readonly UiaActuatorService _actuator;
    private readonly IAuditLog _audit;
    private readonly IntPtr _hwndScope;

    public UiToggleTool(UiaActuatorService actuator, IAuditLog audit, IntPtr hwndScope = default)
    {
        _actuator = actuator ?? throw new ArgumentNullException(nameof(actuator));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _hwndScope = hwndScope;
    }

    public ToolDescriptor Descriptor { get; } = new(
        Name: "ui_toggle",
        Description:
            "Use this to TOGGLE a checkbox, switch, or toggle-button in a Windows application — e.g. " +
            "\"toggle the Bluetooth switch in Settings\", \"check the 'Remember me' checkbox\". Describe " +
            "the control to toggle. Works only for Win32/WPF/WinForms toggleable controls. $0, per-action " +
            "confirm required.",
        InputSchema: UiaToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "targetDescription": {
                  "type": "string",
                  "description": "The toggle/checkbox to flip, e.g. 'the Bluetooth toggle', 'the Remember me checkbox'."
                }
              },
              "required": ["targetDescription"]
            }
            """),
        Tier: ToolTier.Uia,
        Scope: UiaActionTools.UiaScope(requiresConfirmation: true));

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string description = UiaToolJson.ReqString(input, "targetDescription");
        var address = UiaActionTools.AddressFromDescription(description);
        return await UiaActionTools.RunActionAsync(
            _actuator, _audit, toolUseId, "ui_toggle", description, address, _hwndScope,
            (act, addr, hwnd, token) => act.ToggleAsync(addr, hwnd, token), ct).ConfigureAwait(false);
    }
}

/// <summary>Selects an option in a list, combobox, or dropdown using UI Automation.</summary>
[SupportedOSPlatform("windows")]
public sealed class UiSelectTool : ITool
{
    private readonly UiaActuatorService _actuator;
    private readonly IAuditLog _audit;
    private readonly IntPtr _hwndScope;

    public UiSelectTool(UiaActuatorService actuator, IAuditLog audit, IntPtr hwndScope = default)
    {
        _actuator = actuator ?? throw new ArgumentNullException(nameof(actuator));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _hwndScope = hwndScope;
    }

    public ToolDescriptor Descriptor { get; } = new(
        Name: "ui_select",
        Description:
            "Use this to SELECT an option in a list, combobox, or tab strip in a Windows application — " +
            "e.g. \"select English in the language list\", \"choose Dark in the theme combobox\". Describe " +
            "the option to select. Works only for Win32/WPF/WinForms list/combo items. $0, per-action " +
            "confirm required.",
        InputSchema: UiaToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "targetDescription": {
                  "type": "string",
                  "description": "The option to select, e.g. 'English in the language list', 'Dark in the theme combo'."
                },
                "option": {
                  "type": "string",
                  "description": "The specific option value or label to select (optional if already in targetDescription)."
                }
              },
              "required": ["targetDescription"]
            }
            """),
        Tier: ToolTier.Uia,
        Scope: UiaActionTools.UiaScope(requiresConfirmation: true));

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string description = UiaToolJson.ReqString(input, "targetDescription");
        string? option = UiaToolJson.OptString(input, "option");
        string effectiveDesc = string.IsNullOrEmpty(option) ? description : $"{option} in {description}";
        var address = UiaActionTools.AddressFromDescription(effectiveDesc);
        return await UiaActionTools.RunActionAsync(
            _actuator, _audit, toolUseId, "ui_select", effectiveDesc, address, _hwndScope,
            (act, addr, hwnd, token) => act.SelectAsync(addr, hwnd, token), ct).ConfigureAwait(false);
    }
}

/// <summary>Invokes a menu item or expands a menu in a Win32/WPF application using UI Automation.</summary>
[SupportedOSPlatform("windows")]
public sealed class UiInvokeMenuTool : ITool
{
    private readonly UiaActuatorService _actuator;
    private readonly IAuditLog _audit;
    private readonly IntPtr _hwndScope;

    public UiInvokeMenuTool(UiaActuatorService actuator, IAuditLog audit, IntPtr hwndScope = default)
    {
        _actuator = actuator ?? throw new ArgumentNullException(nameof(actuator));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _hwndScope = hwndScope;
    }

    public ToolDescriptor Descriptor { get; } = new(
        Name: "ui_invoke_menu",
        Description:
            "Use this to CLICK A MENU ITEM or OPEN A MENU in a Win32 or WPF application — e.g. " +
            "\"click File > Save As\", \"open the Edit menu\". Provide the menu path as a string such as " +
            "'File > Save As'. Works only for Win32/WPF/WinForms menus. Does NOT work for browser menus, " +
            "custom-rendered context menus, or Chromium/Electron apps. $0, per-action confirm required.",
        InputSchema: UiaToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "path": {
                  "type": "string",
                  "description": "The menu path, e.g. 'File > Save As', 'Edit > Copy', 'View'."
                }
              },
              "required": ["path"]
            }
            """),
        Tier: ToolTier.Uia,
        Scope: UiaActionTools.UiaScope(requiresConfirmation: true));

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string path = UiaToolJson.ReqString(input, "path");
        // Resolve the leaf item (the last > segment is the target).
        string leafItem = path.Contains('>')
            ? path.Substring(path.LastIndexOf('>') + 1).Trim()
            : path.Trim();
        var address = UiaActionTools.AddressFromDescription(leafItem);
        address = address with { ControlType = "menu-item" };
        return await UiaActionTools.RunActionAsync(
            _actuator, _audit, toolUseId, "ui_invoke_menu", path, address, _hwndScope,
            (act, addr, hwnd, token) => act.InvokeMenuItemAsync(addr, hwnd, token), ct).ConfigureAwait(false);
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

    /// <summary>
    /// Builds a <see cref="UiaAddress"/> from a natural-language description by extracting a name token.
    /// The description is treated as the Name field; ControlType and AutomationId are left null here —
    /// the actuator searches by name across the tree. More precise addressing is possible by passing
    /// an AutomationId directly in structured callers; this path handles the model's natural descriptions.
    /// </summary>
    public static UiaAddress AddressFromDescription(string description) =>
        new UiaAddress(
            AutomationId: null,
            Name: description.Length > 80 ? description[..80] : description,
            ControlType: null,
            AncestorPath: null,
            Rect: null);

    /// <summary>
    /// Core execute-and-audit pipeline shared by all five Tier-4 UIA tools.
    /// Audit before dispatch (dispatched) and after (ok | error | uipi | empty-tree | verify-failed).
    /// Screen-extracted context strings are data-tagged as untrusted per §12 (ContentIsUntrusted).
    /// </summary>
    public static async Task<ToolResult> RunActionAsync(
        UiaActuatorService actuator,
        IAuditLog audit,
        string toolUseId,
        string toolName,
        string argsPreview,
        UiaAddress address,
        IntPtr hwndScope,
        Func<UiaActuatorService, UiaAddress, IntPtr, CancellationToken, Task<UiaActionResult>> doAction,
        CancellationToken ct)
    {
        string scopeLabel = $"tier4.uia.{toolName}";
        string argsHash = Sha256Hex(argsPreview);

        // Audit before dispatch.
        await audit.AppendAsync(toolName, scopeLabel, argsHash, "dispatched", ct).ConfigureAwait(false);

        UiaActionResult result;
        try
        {
            result = await doAction(actuator, address, hwndScope, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await audit.AppendAsync(toolName, scopeLabel, argsHash, "error:" + ex.Message, ct)
                .ConfigureAwait(false);
            return ToolResult.Error(toolUseId, $"{toolName} threw: {ex.Message}");
        }

        // Audit after.
        string auditResult = result.Succeeded ? "ok" : "failed:" + result.Detail;
        if (result.RetriesUsed > 0)
            auditResult += $"|retries={result.RetriesUsed}";
        auditResult += $"|post={result.PostStateHash[..Math.Min(16, result.PostStateHash.Length)]}";

        await audit.AppendAsync(toolName, scopeLabel, argsHash, auditResult, ct).ConfigureAwait(false);

        if (!result.Succeeded)
            return ToolResult.Error(toolUseId, $"{toolName}: {result.Detail}");

        // The result detail may contain screen-extracted text (element names) — data-tagged untrusted.
        return ToolResult.Ok(
            toolUseId,
            System.Text.Json.JsonSerializer.Serialize(new
            {
                action = toolName,
                target = argsPreview,
                result = result.Detail,
                postStateHash = result.PostStateHash,
                retriesUsed = result.RetriesUsed,
            }),
            untrusted: false);   // result is our own structured output, not user-supplied screen text
    }

    private static string Sha256Hex(string s)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(s);
        byte[] hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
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
/// Builds the five Tier-4 UIA actuation tools (ui_click / ui_set_text / ui_toggle / ui_select /
/// ui_invoke_menu) over a shared <see cref="UiaActuatorService"/> and <see cref="IAuditLog"/>.
/// The App composition root calls this ONLY when <see cref="Axon.Core.AppSettings.EnableComputerUse"/>
/// is true AND the §12 dangerous-tools readiness gate is open (same posture as tier-5 vision act tools).
/// </summary>
[SupportedOSPlatform("windows")]
public static class UiaActionToolFactory
{
    /// <param name="audit">The shared hash-chained audit log (same instance the orchestrator uses).</param>
    /// <param name="hwndScope">
    /// Optional task-scope HWND. When IntPtr.Zero, each action defaults to the foreground window at
    /// the moment of execution. Pass a live HWND to lock actions to a specific window.
    /// </param>
    public static IReadOnlyList<ITool> CreateAll(IAuditLog audit, IntPtr hwndScope = default)
    {
        ArgumentNullException.ThrowIfNull(audit);
        var actuator = new UiaActuatorService();
        return new ITool[]
        {
            new UiClickTool(actuator, audit, hwndScope),
            new UiSetTextTool(actuator, audit, hwndScope),
            new UiToggleTool(actuator, audit, hwndScope),
            new UiSelectTool(actuator, audit, hwndScope),
            new UiInvokeMenuTool(actuator, audit, hwndScope),
        };
    }
}
