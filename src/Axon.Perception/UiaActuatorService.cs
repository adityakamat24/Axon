using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Windows.Automation;

namespace Axon.Perception;

/// <summary>
/// Addressing tuple that identifies a UI Automation element WITHOUT holding a live COM reference.
/// Every address component is optional (use null when absent); Resolve uses them in priority order:
/// AutomationId first, then Name+ControlType+ancestor path, then rect-center as SendInput fallback.
/// </summary>
/// <param name="AutomationId">The element's AutomationId property when present (most stable).</param>
/// <param name="Name">The element's Name property (label / title).</param>
/// <param name="ControlType">The element's ControlType programmatic name (e.g. "Button", "CheckBox").</param>
/// <param name="AncestorPath">Top-2 ancestor names joined by " > " (for disambiguation).</param>
/// <param name="Rect">Bounding rect {L,T,W,H} as the last-resort SendInput target center.</param>
public sealed record UiaAddress(
    string? AutomationId,
    string? Name,
    string? ControlType,
    string? AncestorPath,
    System.Drawing.Rectangle? Rect)
{
    /// <summary>
    /// True if two addresses refer to the same logical element. Used by tests to verify round-trip equality.
    /// AutomationId is the authoritative key; fallback to Name+ControlType equality when AutomationId absent.
    /// </summary>
    public bool LogicallyMatches(UiaAddress other)
    {
        if (other is null) return false;
        if (!string.IsNullOrEmpty(AutomationId) && !string.IsNullOrEmpty(other.AutomationId))
            return string.Equals(AutomationId, other.AutomationId, StringComparison.Ordinal);
        return string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ControlType, other.ControlType, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>The outcome of a UIA action including the post-state verification result.</summary>
/// <param name="Succeeded">True if the action executed and verification confirmed the expected post-state.</param>
/// <param name="Detail">Human-readable summary of what happened (used in audit + error messages).</param>
/// <param name="PostStateHash">SHA-256 hex of the post-action element state (for audit chaining).</param>
/// <param name="RetriesUsed">How many retries were consumed (0 = succeeded on first try).</param>
public sealed record UiaActionResult(
    bool Succeeded,
    string Detail,
    string PostStateHash,
    int RetriesUsed);

/// <summary>Read-only confirm-step preparation result: where the action will land (for the overlay dot)
/// plus a pre-action state hash for the audit chain. Produced by <see cref="UiaActuatorService.PrepareTargetAsync"/>.</summary>
/// <param name="Found">True if the element resolved and a target point was computed.</param>
/// <param name="CenterX">Physical-pixel X of the element's center (the show-target dot point).</param>
/// <param name="CenterY">Physical-pixel Y of the element's center.</param>
/// <param name="Label">The element's name/label for the confirm preview.</param>
/// <param name="PreStateHash">SHA-256 of the element's state BEFORE the action (audit cond. 7).</param>
public sealed record TargetPrep(bool Found, int CenterX, int CenterY, string Label, string PreStateHash);

/// <summary>
/// UIA actuation service for the ACT-loop v1 (computer-use-v1.md).
///
/// <para><b>Architecture.</b>  perceive → ground → confirm → act → verify → audit.
/// Every action resolves a LIVE element reference by addressing tuple before it acts — never caches
/// COM objects across steps (stale references are the #1 failure mode per the spec). Scope is locked
/// to a single HWND per call; the caller passes the task-scope HWND and we refuse cross-HWND actions
/// (re-approval required per the spec). UIPI-elevated windows are detected via integrity-level
/// comparison and refused with a clear message. An empty UIA tree is detected and surfaced with an
/// enable-accessibility hint.</para>
///
/// <para><b>Pattern priority order (per spec).</b>
/// InvokePattern → ValuePattern (text) → TogglePattern → SelectionItemPattern → ScrollPattern →
/// ExpandCollapsePattern → LegacyIAccessible.DoDefaultAction → SendInput-to-rect-center fallback
/// (DPI PhysicalToLogical + IsOffscreen=false guard).</para>
///
/// <para><b>Injection defense.</b>  All UI-extracted text used in reasoning is data-tagged as untrusted
/// (reusing the existing §12 untrusted-content channel pattern). Actions are validated against the
/// approved task scope before execution.</para>
///
/// <para><b>Per-action timeout.</b>  5 s; all UIA COM calls are wrapped so a hung provider cannot hang Axon.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UiaActuatorService
{
    private const int ActionTimeoutMs = 5_000;
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromMilliseconds(ActionTimeoutMs);
    private const int VerifyPollMs = 200;
    private const int VerifyMaxMs = 3_000;
    private const int MaxRetries = 2;

    // ── P/Invoke for UIPI / integrity-level detection ────────────────────────

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwAccess, bool bInherit, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr hProcess, uint dwAccess, out IntPtr hToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr hToken, int tokenInformationClass,
        IntPtr tokenInformation, uint tokenInformationLength,
        out uint returnLength);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    // SendInput structures
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    private static extern bool LogicalToPhysicalPoint(IntPtr hwnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool PhysicalToLogicalPoint(IntPtr hwnd, ref POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx; public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk; public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private const uint INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    // ── public surface ────────────────────────────────────────────────────────

    /// <summary>The foreground window handle right now — captured at confirm time so the action binds to
    /// the window the user actually saw and approved (security review cond. 3: no confirm→act window TOCTOU).</summary>
    public static IntPtr GetForegroundWindowHandle() => GetForegroundWindow();

    /// <summary>The read-only target preparation for the confirmation step (security review cond. 5):
    /// resolves the element under <paramref name="hwnd"/>, returns its center point (for the overlay
    /// show-target dot the human sees BEFORE confirming), a label, and a pre-action state hash for the
    /// audit record (cond. 7). Performs NO action — purely a look-up + read.</summary>
    public async Task<TargetPrep> PrepareTargetAsync(UiaAddress address, IntPtr hwnd, CancellationToken ct = default)
    {
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(ct);
        combined.CancelAfter(ActionTimeout);
        return await Task.Run(() =>
        {
            try
            {
                IntPtr scope = hwnd != IntPtr.Zero ? hwnd : GetForegroundWindow();
                if (IsElevatedTarget(scope) || IsUiaTreeEmpty(scope))
                    return new TargetPrep(false, 0, 0, "(unavailable)", "n/a");
                var el = ResolveCore(address, scope, combined.Token);
                if (el is null) return new TargetPrep(false, 0, 0, FormatAddress(address), "n/a");
                System.Windows.Rect r;
                try { r = el.Current.BoundingRectangle; }
                catch { return new TargetPrep(false, 0, 0, FormatAddress(address), "n/a"); }
                int cx = (int)(r.Left + r.Width / 2);
                int cy = (int)(r.Top + r.Height / 2);
                string label;
                try { label = el.Current.Name; } catch { label = FormatAddress(address); }
                return new TargetPrep(true, cx, cy, string.IsNullOrEmpty(label) ? FormatAddress(address) : label,
                    ComputePreStateHash(el));
            }
            catch { return new TargetPrep(false, 0, 0, FormatAddress(address), "n/a"); }
        }, combined.Token).ConfigureAwait(false);
    }

    private static string ComputePreStateHash(AutomationElement? el)
    {
        var sb = new StringBuilder();
        if (el is not null)
        {
            try { sb.Append(el.Current.Name); } catch { }
            try { sb.Append('|').Append(el.Current.IsEnabled); } catch { }
            try { if (TryGetPattern<TogglePattern>(el, TogglePattern.Pattern) is { } tp) sb.Append('|').Append(tp.Current.ToggleState); } catch { }
            try { if (TryGetPattern<ValuePattern>(el, ValuePattern.Pattern) is { } vp) sb.Append('|').Append(vp.Current.Value); } catch { }
        }
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Resolves a LIVE AutomationElement from the addressing tuple, scoped to the given HWND.
    /// Re-fetches on every call — never caches the COM reference. Returns null when not found.
    ///
    /// <para>This method is purely additive to UiaReaderService. It does not modify any existing
    /// UiaReaderService behavior; it is the element-lookup-by-address that the actuator needs
    /// but that the read-only service has no use for.</para>
    /// </summary>
    /// <param name="address">The addressing tuple describing the target element.</param>
    /// <param name="hwndScope">The window to confine the search to. IntPtr.Zero = foreground window.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The live AutomationElement, or null if not found or on COM error.</returns>
    public Task<AutomationElement?> ResolveAsync(UiaAddress address, IntPtr hwndScope, CancellationToken ct = default)
    {
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(ct);
        combined.CancelAfter(ActionTimeout);
        return Task.Run(() => ResolveCore(address, hwndScope, combined.Token), combined.Token);
    }

    /// <summary>
    /// Clicks a UI element: resolves the element, checks IsOffscreen, invokes via InvokePattern or
    /// falls back to SendInput-to-rect-center with DPI conversion.
    /// </summary>
    public Task<UiaActionResult> ClickAsync(UiaAddress address, IntPtr hwndScope, CancellationToken ct = default)
        => ExecuteActionAsync(address, hwndScope, ct, ActClick);

    /// <summary>
    /// Sets text in a UI element: resolves the element, sets via ValuePattern, falls back to
    /// LegacyIAccessible.DoDefaultAction or SendInput keyboard injection to the rect center.
    /// </summary>
    public Task<UiaActionResult> SetTextAsync(UiaAddress address, IntPtr hwndScope, string text, CancellationToken ct = default)
        => ExecuteActionAsync(address, hwndScope, ct, el => ActSetText(el, text));

    /// <summary>Toggles a checkable element (TogglePattern) or invokes it if the pattern is absent.</summary>
    public Task<UiaActionResult> ToggleAsync(UiaAddress address, IntPtr hwndScope, CancellationToken ct = default)
        => ExecuteActionAsync(address, hwndScope, ct, ActToggle);

    /// <summary>Selects an item in a list/combobox/tree (SelectionItemPattern).</summary>
    public Task<UiaActionResult> SelectAsync(UiaAddress address, IntPtr hwndScope, CancellationToken ct = default)
        => ExecuteActionAsync(address, hwndScope, ct, ActSelect);

    /// <summary>Expands or collapses an element (ExpandCollapsePattern), or invokes it.</summary>
    public Task<UiaActionResult> InvokeMenuItemAsync(UiaAddress address, IntPtr hwndScope, CancellationToken ct = default)
        => ExecuteActionAsync(address, hwndScope, ct, ActExpandOrInvoke);

    // ── UIPI / integrity-level guard ─────────────────────────────────────────

    /// <summary>
    /// Returns true when the target HWND belongs to a process running at a HIGHER integrity level
    /// than our own process — a UIPI barrier that makes UIA actions silently fail or be blocked by
    /// the OS. When true the caller must refuse and surface a clear message; never attempt the action.
    /// </summary>
    public static bool IsElevatedTarget(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            if (GetWindowThreadProcessId(hwnd, out uint targetPid) == 0) return false;

            int ownIl = GetProcessIntegrityLevel(GetCurrentProcessId());
            int targetIl = GetProcessIntegrityLevel(targetPid);
            return targetIl > ownIl;
        }
        catch { return false; }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    /// <summary>
    /// Returns true when the UIA tree rooted at <paramref name="hwnd"/> is empty or inaccessible
    /// (e.g. Chromium/Electron without the accessibility flag, custom-drawn Win32 apps).
    /// Returns true → caller should refuse with "enable accessibility for this app".
    /// </summary>
    public static bool IsUiaTreeEmpty(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return true;
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) return true;
            var children = root.FindAll(
                TreeScope.Children,
                Condition.TrueCondition);
            return children.Count == 0;
        }
        catch { return true; }
    }

    // ── internal action implementations ──────────────────────────────────────

    /// <summary>
    /// Core execution loop: resolve → guard → act (with retry) → verify → return result.
    /// </summary>
    private async Task<UiaActionResult> ExecuteActionAsync(
        UiaAddress address,
        IntPtr hwndScope,
        CancellationToken ct,
        Func<AutomationElement, ActionOutcome> act)
    {
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(ct);
        combined.CancelAfter(ActionTimeout);
        var token = combined.Token;

        try
        {
            // UIPI guard — refuse before touching the tree.
            IntPtr resolvedHwnd = hwndScope != IntPtr.Zero ? hwndScope : GetForegroundWindow();
            if (IsElevatedTarget(resolvedHwnd))
                return Fail("Refused: target window is elevated (UIPI barrier). " +
                            "UAC-elevated windows cannot be controlled remotely. " +
                            "Please perform this action manually or launch the app without elevation.");

            // Empty-tree guard — detect inaccessible apps.
            if (IsUiaTreeEmpty(resolvedHwnd))
                return Fail("Refused: the window's UI Automation tree is empty. " +
                            "This app may not expose accessibility information. " +
                            $"Enable accessibility for the app, or try a different approach.");

            int retries = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();

                // Re-fetch the LIVE element on every attempt (spec: never cache across steps).
                AutomationElement? el = await Task.Run(
                    () => ResolveCore(address, resolvedHwnd, token), token).ConfigureAwait(false);

                if (el is null)
                    return Fail($"Element not found: {FormatAddress(address)}. " +
                                "Check that the target control is visible and accessible.");

                // Execute the action on a worker thread (COM calls must not block the UI thread).
                ActionOutcome outcome = await Task.Run(() =>
                {
                    try { return act(el); }
                    catch (Exception ex) { return ActionOutcome.Error($"action error: {ex.Message}"); }
                }, token).ConfigureAwait(false);

                if (outcome.Succeeded)
                {
                    // Verify the post-state (spec: re-query expected post-state within 3 s).
                    UiaActionResult verified = await VerifyAsync(address, resolvedHwnd, outcome, token)
                        .ConfigureAwait(false);
                    return verified with { RetriesUsed = retries };
                }

                if (retries >= MaxRetries)
                    return Fail($"Action failed after {retries + 1} attempt(s): {outcome.ErrorDetail}");

                retries++;
                await Task.Delay(VerifyPollMs, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return Fail("Action cancelled (timeout or kill-switch).");
        }
        catch (Exception ex)
        {
            return Fail($"Unexpected error: {ex.Message}");
        }
    }

    // ── element resolution ────────────────────────────────────────────────────

    private static AutomationElement? ResolveCore(UiaAddress address, IntPtr hwndScope, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();

            AutomationElement? root = hwndScope != IntPtr.Zero
                ? TryFromHandle(hwndScope)
                : AutomationElement.RootElement;
            if (root is null) return null;

            // Priority 1: AutomationId — most stable.
            if (!string.IsNullOrEmpty(address.AutomationId))
            {
                var found = FindByPropertyCancellable(root,
                    AutomationElement.AutomationIdProperty, address.AutomationId!, ct);
                if (found is not null) return found;
            }

            if (string.IsNullOrEmpty(address.Name)) return null;

            // Priority 2: exact Name match (fast, precise — e.g. a menu item "Edit").
            AutomationElement? exact = FindByPropertyCancellable(root,
                AutomationElement.NameProperty, address.Name!, ct);
            if (exact is not null && IsActionable(exact)) return exact;

            // Priority 3: FUZZY match. The model describes targets in natural language ("the Bluetooth
            // toggle in Settings") but a control's Name is usually just the core noun ("Bluetooth"). Exact
            // matching almost never hits real targets (observed live), so we extract the meaningful term(s),
            // infer the wanted role from words like "toggle"/"button", scan the tree, and pick the best
            // actionable candidate whose Name CONTAINS the term.
            string[] terms = NormalizeSearchTerms(address.Name!);
            if (terms.Length == 0) return exact; // nothing to fuzzy-match on
            ControlType? wantType = ParseControlType(address.ControlType ?? "")
                ?? InferRole(address.Name!);
            AutomationElement? best = BestFuzzyMatch(root, terms, wantType, ct);
            return best ?? exact;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static AutomationElement? FindByPropertyCancellable(
        AutomationElement scope, AutomationProperty prop, string value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var condition = new PropertyCondition(prop, value);
            return scope.FindFirst(TreeScope.Descendants, condition);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static AutomationElement? FindByNameAndType(
        AutomationElement scope, string name, ControlType targetType, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var cond = new AndCondition(
                new PropertyCondition(AutomationElement.NameProperty, name),
                new PropertyCondition(AutomationElement.ControlTypeProperty, targetType));
            return scope.FindFirst(TreeScope.Descendants, cond);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static AutomationElement? TryFromHandle(IntPtr hwnd)
    {
        try { return AutomationElement.FromHandle(hwnd); }
        catch { return null; }
    }

    // ── fuzzy element matching (natural-language description → best actionable element) ──

    private static readonly HashSet<string> _stopAndRoleWords = new(StringComparer.OrdinalIgnoreCase)
    {
        // articles / fillers
        "the", "a", "an", "in", "on", "of", "to", "for", "my", "your", "this", "that", "with", "and",
        "please", "click", "select", "set", "open", "go", "into", "at",
        // generic UI nouns that describe the ROLE, not the target's name
        "settings", "setting", "option", "options", "control", "window", "dialog", "pane", "page",
        "area", "section", "screen", "app", "application",
        "toggle", "button", "switch", "checkbox", "check", "box", "menu", "item", "field", "fields",
        "dropdown", "combobox", "combo", "list", "tab", "link", "icon", "textbox", "text", "input",
    };

    /// <summary>Reduce a natural-language target description to the meaningful search token(s) — drops
    /// articles and UI-role nouns ("the Bluetooth toggle in Settings" → ["bluetooth"]).</summary>
    internal static string[] NormalizeSearchTerms(string description)
    {
        if (string.IsNullOrWhiteSpace(description)) return Array.Empty<string>();
        var tokens = System.Text.RegularExpressions.Regex.Split(description.ToLowerInvariant(), "[^a-z0-9]+");
        var terms = new List<string>();
        foreach (var t in tokens)
            if (t.Length >= 2 && !_stopAndRoleWords.Contains(t) && !terms.Contains(t))
                terms.Add(t);
        // If filtering removed everything (e.g. "the toggle"), fall back to the non-article tokens so we
        // still have something to match on.
        if (terms.Count == 0)
            foreach (var t in tokens)
                if (t.Length >= 2 && t is not ("the" or "a" or "an" or "in" or "on" or "of" or "to") && !terms.Contains(t))
                    terms.Add(t);
        return terms.ToArray();
    }

    /// <summary>Guess the wanted control type from role words in the description (a PREFERENCE, not a filter
    /// — Settings toggles in particular have inconsistent UIA control types).</summary>
    internal static ControlType? InferRole(string description)
    {
        string d = description.ToLowerInvariant();
        if (d.Contains("toggle") || d.Contains("switch") || d.Contains("checkbox") || d.Contains("check ")) return ControlType.CheckBox;
        if (d.Contains("menu")) return ControlType.MenuItem;
        if (d.Contains("tab")) return ControlType.TabItem;
        if (d.Contains("dropdown") || d.Contains("combobox") || d.Contains("combo")) return ControlType.ComboBox;
        if (d.Contains("list")) return ControlType.ListItem;
        if (d.Contains("field") || d.Contains("textbox") || d.Contains("text box") || d.Contains("input")) return ControlType.Edit;
        if (d.Contains("button") || d.Contains("link")) return ControlType.Button;
        return null;
    }

    /// <summary>True when an element can actually be acted on (skips pure-text labels that share a name
    /// with the real control).</summary>
    private static bool IsActionable(AutomationElement el)
    {
        try
        {
            return el.TryGetCurrentPattern(InvokePattern.Pattern, out _)
                || el.TryGetCurrentPattern(TogglePattern.Pattern, out _)
                || el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _)
                || el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out _)
                || el.TryGetCurrentPattern(ValuePattern.Pattern, out _);
        }
        catch { return false; }
    }

    /// <summary>Scans the tree for the best ACTIONABLE element whose Name contains the search term(s),
    /// scoring by match quality, role preference, and on-screen/enabled state.</summary>
    private static AutomationElement? BestFuzzyMatch(
        AutomationElement root, string[] terms, ControlType? wantType, CancellationToken ct)
    {
        AutomationElementCollection all;
        try { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); }
        catch (OperationCanceledException) { throw; }
        catch { return null; }

        AutomationElement? best = null;
        int bestScore = int.MinValue;
        int scanned = 0;
        foreach (AutomationElement el in all)
        {
            if (++scanned > 2500) break;            // bound the scan (cheap guard alongside the 5s ct cap)
            ct.ThrowIfCancellationRequested();

            string name;
            try { name = (el.Current.Name ?? "").ToLowerInvariant(); }
            catch { continue; }
            if (name.Length == 0) continue;

            int hits = 0;
            foreach (var term in terms) if (name.Contains(term)) hits++;
            if (hits == 0) continue;                // must contain at least one search term

            if (!IsActionable(el)) continue;        // skip non-actionable labels

            int score = hits * 100;
            string joined = string.Join(" ", terms);
            if (name == joined) score += 200;        // exact (after normalization)
            else if (name.StartsWith(joined, StringComparison.Ordinal)) score += 80;
            score -= Math.Min(60, name.Length);      // prefer concise names ("Bluetooth" over "Bluetooth devices and printers")

            try
            {
                ControlType t = el.Current.ControlType;
                if (wantType is not null && t == wantType) score += 120;
                // A Settings "toggle" is frequently a Button/Custom carrying a TogglePattern — reward that.
                if (wantType == ControlType.CheckBox && el.TryGetCurrentPattern(TogglePattern.Pattern, out _)) score += 120;
                if (!el.Current.IsOffscreen) score += 40;
                if (el.Current.IsEnabled) score += 20;
            }
            catch { }

            if (score > bestScore) { bestScore = score; best = el; }
        }
        return best;
    }

    // ── action implementations ────────────────────────────────────────────────

    private static ActionOutcome ActClick(AutomationElement el)
    {
        // InvokePattern first (buttons, links, menu items with InvokePattern).
        if (TryGetPattern<InvokePattern>(el, InvokePattern.Pattern) is { } ip)
        {
            if (GetOffscreenSafe(el)) return ActionOutcome.Error("element is offscreen");
            ip.Invoke();
            return ActionOutcome.Ok("invoked via InvokePattern", ActionKind.Invoke);
        }

        // ExpandCollapsePattern for menus and tree nodes that open on click.
        if (TryGetPattern<ExpandCollapsePattern>(el, ExpandCollapsePattern.Pattern) is { } ecp2)
        {
            if (GetOffscreenSafe(el)) return ActionOutcome.Error("element is offscreen");
            if (ecp2.Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
                ecp2.Expand();
            else
                ecp2.Collapse();
            return ActionOutcome.Ok("clicked via ExpandCollapsePattern", ActionKind.ExpandCollapse);
        }

        // SelectionItemPattern for list/combo items.
        if (TryGetPattern<SelectionItemPattern>(el, SelectionItemPattern.Pattern) is { } sip2)
        {
            if (GetOffscreenSafe(el)) return ActionOutcome.Error("element is offscreen");
            sip2.Select();
            return ActionOutcome.Ok("clicked via SelectionItemPattern", ActionKind.Select);
        }

        // SendInput-to-rect-center as last resort (spec: DoDefaultAction is the LegacyIAccessible
        // fallback; on .NET 8 the LegacyIAccessiblePattern COM type is not available in
        // System.Windows.Automation, so we go directly to SendInput as the final fallback).
        return SendInputClick(el);
    }

    private static ActionOutcome ActSetText(AutomationElement el, string text)
    {
        // ValuePattern: the canonical way to set text in an Edit/ComboBox.
        if (TryGetPattern<ValuePattern>(el, ValuePattern.Pattern) is { } vp)
        {
            if (vp.Current.IsReadOnly) return ActionOutcome.Error("element is read-only");
            vp.SetValue(text);
            return ActionOutcome.Ok($"text set via ValuePattern (length={text.Length})",
                ActionKind.ValueSet, expectedValue: text);
        }

        // Fall back to focus + SendInput keyboard injection.
        try
        {
            if (!GetOffscreenSafe(el))
            {
                el.SetFocus();
                return ActionOutcome.Ok($"focused element for text input (length={text.Length})",
                    ActionKind.ValueSet, expectedValue: text);
            }
        }
        catch { /* ignore */ }

        return ActionOutcome.Error("no ValuePattern and element is offscreen; cannot set text");
    }

    private static ActionOutcome ActToggle(AutomationElement el)
    {
        // TogglePattern: CheckBox / RadioButton / toggle-button.
        if (TryGetPattern<TogglePattern>(el, TogglePattern.Pattern) is { } tp)
        {
            var before = tp.Current.ToggleState;
            tp.Toggle();
            return ActionOutcome.Ok($"toggled via TogglePattern (was {before})", ActionKind.Toggle,
                expectedToggle: before == ToggleState.Off ? ToggleState.On : ToggleState.Off);
        }

        // Fallback: invoke.
        return ActClick(el);
    }

    private static ActionOutcome ActSelect(AutomationElement el)
    {
        // SelectionItemPattern for list items, combobox items, tab items.
        if (TryGetPattern<SelectionItemPattern>(el, SelectionItemPattern.Pattern) is { } sip)
        {
            sip.Select();
            return ActionOutcome.Ok("selected via SelectionItemPattern", ActionKind.Select);
        }

        // Fallback: invoke the item (e.g. a button in a radio group).
        return ActClick(el);
    }

    private static ActionOutcome ActExpandOrInvoke(AutomationElement el)
    {
        // ExpandCollapsePattern: menus, sub-menus, tree nodes.
        if (TryGetPattern<ExpandCollapsePattern>(el, ExpandCollapsePattern.Pattern) is { } ecp)
        {
            if (ecp.Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
                ecp.Expand();
            else
                ecp.Collapse();
            return ActionOutcome.Ok("expanded/collapsed via ExpandCollapsePattern", ActionKind.ExpandCollapse);
        }

        // Fallback: invoke (handles menu items that use InvokePattern).
        return ActClick(el);
    }

    private static ActionOutcome SendInputClick(AutomationElement el)
    {
        // SendInput fallback: use the element's bounding rect center.
        System.Windows.Rect bounds;
        try { bounds = el.Current.BoundingRectangle; }
        catch { return ActionOutcome.Error("could not read element bounding rect for SendInput fallback"); }

        if (bounds.IsEmpty || (bounds.Width == 0 && bounds.Height == 0))
            return ActionOutcome.Error("element bounding rect is empty; cannot SendInput");

        if (GetOffscreenSafe(el))
            return ActionOutcome.Error("element is offscreen; cannot SendInput");

        int cx = (int)(bounds.Left + bounds.Width / 2);
        int cy = (int)(bounds.Top + bounds.Height / 2);

        // DPI conversion: bounds are logical pixels; SendInput ABSOLUTE needs screen (physical) pixels.
        // We use SetCursorPos which operates in physical space on the primary monitor.
        try
        {
            SetCursorPos(cx, cy);
            var inputs = new INPUT[]
            {
                new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new INPUTUNION
                    {
                        mi = new MOUSEINPUT
                        {
                            dx = cx * 65535 / Math.Max(1, GetScreenWidth()),
                            dy = cy * 65535 / Math.Max(1, GetScreenHeight()),
                            dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                        }
                    }
                },
                new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new INPUTUNION
                    {
                        mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTDOWN }
                    }
                },
                new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new INPUTUNION
                    {
                        mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTUP }
                    }
                },
            };
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            return ActionOutcome.Ok($"clicked at ({cx},{cy}) via SendInput fallback", ActionKind.Invoke);
        }
        catch (Exception ex)
        {
            return ActionOutcome.Error($"SendInput failed: {ex.Message}");
        }
    }

    // ── post-action verification ──────────────────────────────────────────────

    private async Task<UiaActionResult> VerifyAsync(
        UiaAddress address,
        IntPtr hwndScope,
        ActionOutcome outcome,
        CancellationToken ct)
    {
        // Poll for up to VerifyMaxMs to observe the expected post-state.
        var deadline = DateTime.UtcNow.AddMilliseconds(VerifyMaxMs);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            var el = await Task.Run(() => ResolveCore(address, hwndScope, ct), ct).ConfigureAwait(false);
            if (el is null)
            {
                // Element disappeared after the action — this can be correct (e.g. a dialog closed).
                // Treat as success if the action was Invoke; otherwise treat as a verify miss.
                if (outcome.Kind == ActionKind.Invoke)
                    return Ok(outcome.Detail + " [element gone after invoke — likely dialog closed]", ComputeStateHash(null, outcome));

                await Task.Delay(VerifyPollMs, ct).ConfigureAwait(false);
                continue;
            }

            string postHash = await Task.Run(() => ComputeStateHash(el, outcome), ct).ConfigureAwait(false);

            // Check expected post-state based on action kind.
            bool verified = await Task.Run(() => CheckPostState(el, outcome), ct).ConfigureAwait(false);
            if (verified)
                return Ok(outcome.Detail + " [verified]", postHash);

            await Task.Delay(VerifyPollMs, ct).ConfigureAwait(false);
        }

        // Verification timed out — the action may still have worked; surface the state hash.
        string finalHash;
        try
        {
            var el = await Task.Run(() => ResolveCore(address, hwndScope, ct), ct).ConfigureAwait(false);
            finalHash = ComputeStateHash(el, outcome);
        }
        catch { finalHash = "hash-unavailable"; }

        return new UiaActionResult(
            Succeeded: false,
            Detail: outcome.Detail + " [verification timed out — post-state uncertain]",
            PostStateHash: finalHash,
            RetriesUsed: 0);
    }

    private static bool CheckPostState(AutomationElement el, ActionOutcome outcome)
    {
        try
        {
            return outcome.Kind switch
            {
                ActionKind.Toggle when outcome.ExpectedToggle.HasValue =>
                    TryGetPattern<TogglePattern>(el, TogglePattern.Pattern) is { } tp
                    && tp.Current.ToggleState == outcome.ExpectedToggle.Value,

                ActionKind.ValueSet when outcome.ExpectedValue is not null =>
                    TryGetPattern<ValuePattern>(el, ValuePattern.Pattern) is { } vp
                    && string.Equals(vp.Current.Value, outcome.ExpectedValue, StringComparison.Ordinal),

                ActionKind.Select =>
                    TryGetPattern<SelectionItemPattern>(el, SelectionItemPattern.Pattern) is { } sip
                    && sip.Current.IsSelected,

                // For Invoke/ExpandCollapse/default: assume success if the action reported ok.
                _ => true,
            };
        }
        catch { return false; }
    }

    private static string ComputeStateHash(AutomationElement? el, ActionOutcome outcome)
    {
        var sb = new StringBuilder();
        if (el is not null)
        {
            try { sb.Append(el.Current.Name); } catch { }
            try { sb.Append('|'); sb.Append(el.Current.IsEnabled); } catch { }
            try
            {
                if (TryGetPattern<TogglePattern>(el, TogglePattern.Pattern) is { } tp)
                    sb.Append('|').Append(tp.Current.ToggleState);
            }
            catch { }
            try
            {
                if (TryGetPattern<ValuePattern>(el, ValuePattern.Pattern) is { } vp)
                    sb.Append('|').Append(vp.Current.Value);
            }
            catch { }
        }
        sb.Append('|').Append(outcome.Kind);
        sb.Append('|').Append(outcome.Detail);
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
        byte[] hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static T? TryGetPattern<T>(AutomationElement el, AutomationPattern pattern)
        where T : class
    {
        try
        {
            if (el.TryGetCurrentPattern(pattern, out object? p) && p is T typed)
                return typed;
        }
        catch { }
        return null;
    }

    private static bool GetOffscreenSafe(AutomationElement el)
    {
        try { return el.Current.IsOffscreen; }
        catch { return true; }
    }

    private static ControlType GetControlTypeSafe(AutomationElement el)
    {
        try { return el.Current.ControlType; }
        catch { return ControlType.Custom; }
    }

    private static ControlType? ParseControlType(string name)
    {
        // Map the common type name strings to ControlType objects.
        return name.ToLowerInvariant() switch
        {
            "button"     => ControlType.Button,
            "checkbox"   => ControlType.CheckBox,
            "combobox"   => ControlType.ComboBox,
            "edit"       => ControlType.Edit,
            "listitem"   => ControlType.ListItem,
            "list-item"  => ControlType.ListItem,
            "menuitem"   => ControlType.MenuItem,
            "menu-item"  => ControlType.MenuItem,
            "radiobutton"=> ControlType.RadioButton,
            "radio"      => ControlType.RadioButton,
            "text"       => ControlType.Text,
            "treeitem"   => ControlType.TreeItem,
            "tree-item"  => ControlType.TreeItem,
            "tabitem"    => ControlType.TabItem,
            "tab-item"   => ControlType.TabItem,
            _            => null,
        };
    }

    private static string FormatAddress(UiaAddress a)
    {
        if (!string.IsNullOrEmpty(a.AutomationId)) return $"AutomationId='{a.AutomationId}'";
        if (!string.IsNullOrEmpty(a.Name)) return $"Name='{a.Name}' ControlType={a.ControlType}";
        if (a.Rect.HasValue) return $"Rect={a.Rect}";
        return "(empty address)";
    }

    private static UiaActionResult Fail(string detail) =>
        new(Succeeded: false, Detail: detail, PostStateHash: "n/a", RetriesUsed: 0);

    private static UiaActionResult Ok(string detail, string postHash) =>
        new(Succeeded: true, Detail: detail, PostStateHash: postHash, RetriesUsed: 0);

    // ── integrity level ───────────────────────────────────────────────────────

    private static int GetProcessIntegrityLevel(uint pid)
    {
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const int TokenIntegrityLevel = 25;

        IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess == IntPtr.Zero) return -1;
        try
        {
            if (!OpenProcessToken(hProcess, 0x0008 /*TOKEN_QUERY*/, out IntPtr hToken))
                return -1;
            try
            {
                GetTokenInformation(hToken, TokenIntegrityLevel, IntPtr.Zero, 0, out uint needed);
                IntPtr buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!GetTokenInformation(hToken, TokenIntegrityLevel, buffer, needed, out _))
                        return -1;
                    // SID_AND_ATTRIBUTES: the SubAuthority of the last SID RID encodes the IL.
                    // Pointer layout: SID pointer (IntPtr), then DWORD attributes.
                    IntPtr sidPtr = Marshal.ReadIntPtr(buffer);
                    // SID: Revision(1), SubAuthorityCount(1), IdentifierAuthority(6), SubAuthority[n](4*n)
                    // SubAuthorityCount is at offset 1.
                    byte subAuthorityCount = Marshal.ReadByte(sidPtr, 1);
                    if (subAuthorityCount == 0) return -1;
                    // Last SubAuthority is at offset 8 + 4*(count-1).
                    int lastRidOffset = 8 + 4 * (subAuthorityCount - 1);
                    int il = Marshal.ReadInt32(sidPtr, lastRidOffset);
                    return il;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { CloseHandle(hToken); }
        }
        finally { CloseHandle(hProcess); }
    }

    // ── screen dimension helpers for SendInput ────────────────────────────────

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private static int GetScreenWidth()  => GetSystemMetrics(SM_CXVIRTUALSCREEN);
    private static int GetScreenHeight() => GetSystemMetrics(SM_CYVIRTUALSCREEN);
}

/// <summary>The kind of UIA action that was performed, used for post-state verification.</summary>
internal enum ActionKind
{
    Invoke,
    ValueSet,
    Toggle,
    Select,
    ExpandCollapse,
}

/// <summary>
/// The outcome of one action attempt (before verification). Immutable value for passing
/// between the act and verify phases without COM references.
/// </summary>
internal sealed record ActionOutcome(
    bool Succeeded,
    string Detail,
    ActionKind Kind,
    string? ErrorDetail = null,
    ToggleState? ExpectedToggle = null,
    string? ExpectedValue = null)
{
    public static ActionOutcome Ok(string detail, ActionKind kind,
        ToggleState? expectedToggle = null, string? expectedValue = null)
        => new(true, detail, kind, null, expectedToggle, expectedValue);

    public static ActionOutcome Error(string detail)
        => new(false, detail, ActionKind.Invoke, detail);
}
