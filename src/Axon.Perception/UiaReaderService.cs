using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows.Automation;
using System.Text;

namespace Axon.Perception;

/// <summary>
/// Reads structured text from a Windows UI Automation tree and formats it into a compact readable
/// digest: window title, then per-pane sections, each line tagged with control type (e.g. [button] Save,
/// [edit "Search"] current text).
///
/// <para><b>Safety.</b> The tree walk is depth-capped (~12), element-capped (~800), and time-capped (~1.5 s)
/// using a CancellationToken fed to a worker thread — a hung or slow provider cannot block Axon.
/// COM exceptions per element are caught and skipped (never throw to the caller).</para>
///
/// <para><b>Separability.</b> The walk phase produces a flat list of <see cref="ElementEntry"/> records;
/// the format phase consumes them. This lets unit tests verify digest formatting without UIA.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UiaReaderService
{
    // Hard limits — keep the walker from hanging on a massively complex tree.
    private const int DefaultMaxChars   = 6000;
    private const int MaxDepth          = 12;
    private const int MaxElements       = 800;
    private static readonly TimeSpan WalkTimeout = TimeSpan.FromMilliseconds(1500);

    // Control types we extract text from (everything else is skipped for signal-to-noise).
    private static readonly ControlType[] MeaningfulTypes = new[]
    {
        ControlType.Text,
        ControlType.Edit,
        ControlType.Document,
        ControlType.ListItem,
        ControlType.Button,
        ControlType.CheckBox,
        ControlType.RadioButton,
        ControlType.Tab,
        ControlType.TabItem,
        ControlType.Header,
        ControlType.HeaderItem,
        ControlType.Hyperlink,
        ControlType.MenuItem,
        ControlType.StatusBar,
        ControlType.ToolBar,
        ControlType.ComboBox,
        ControlType.DataItem,
        ControlType.TreeItem,
    };

    private static readonly HashSet<ControlType> MeaningfulSet =
        new(MeaningfulTypes);

    // Pane/group types used to name sections.
    private static readonly HashSet<ControlType> PaneTypes = new()
    {
        ControlType.Pane,
        ControlType.Group,
        ControlType.Window,
        ControlType.Custom,
    };

    // ── public surface ────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns a compact digest of the FOREGROUND window's UI Automation tree.
    /// Never throws — if the foreground window cannot be read a descriptive error string is returned.
    /// </summary>
    public Task<string> ReadForegroundWindowAsync(int maxChars = DefaultMaxChars,
        CancellationToken ct = default)
    {
        return ReadWindowCoreAsync(null, maxChars, ct);
    }

    /// <summary>
    /// Returns a compact digest of the first top-level window whose title contains
    /// <paramref name="titleSubstring"/> (case-insensitive). Never throws.
    /// </summary>
    public Task<string> ReadWindowAsync(string titleSubstring, int maxChars = DefaultMaxChars,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(titleSubstring))
            return ReadWindowCoreAsync(null, maxChars, ct);
        return ReadWindowCoreAsync(titleSubstring, maxChars, ct);
    }

    // ── internal / testable pieces ────────────────────────────────────────────────

    /// <summary>
    /// An element extracted from the automation tree (the walk's output, the formatter's input).
    /// Exposed as <c>internal</c> so tests can build fake lists and verify formatting independently.
    /// </summary>
    internal sealed record ElementEntry(
        string ControlTypeName,
        string? Label,
        string? Value,
        int Depth,
        string? PaneTitle);

    /// <summary>
    /// Formats a flat list of <see cref="ElementEntry"/> records (already collected from the walk)
    /// into the digest string. Pure function — testable without UIA.
    /// </summary>
    internal static string FormatDigest(
        string windowTitle,
        IReadOnlyList<ElementEntry> elements,
        int maxChars)
    {
        var sb = new StringBuilder();
        sb.Append("Window: ").AppendLine(windowTitle);

        string? currentPane = null;
        var seenLines = new HashSet<string>(StringComparer.Ordinal);

        foreach (var el in elements)
        {
            // Section heading when pane changes.
            if (el.PaneTitle != null && el.PaneTitle != currentPane)
            {
                currentPane = el.PaneTitle;
                sb.Append('[').Append(currentPane).AppendLine("]");
            }

            string line = BuildLine(el);
            if (string.IsNullOrWhiteSpace(line))
                continue;
            // Dedupe exact duplicates.
            if (!seenLines.Add(line))
                continue;

            sb.AppendLine(line);

            if (sb.Length >= maxChars)
            {
                sb.AppendLine("[… truncated]");
                break;
            }
        }

        return sb.ToString();
    }

    // ── private helpers ───────────────────────────────────────────────────────────

    private Task<string> ReadWindowCoreAsync(string? titleSubstring, int maxChars, CancellationToken ct)
    {
        // All UIA COM calls MUST run on a worker thread, time-boxed.
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(ct);
        combined.CancelAfter(WalkTimeout);
        var token = combined.Token;

        return Task.Run(() =>
        {
            try
            {
                AutomationElement? root = FindRootWindow(titleSubstring, token);
                if (root is null)
                    return titleSubstring is null
                        ? "UIA: no foreground window found."
                        : $"UIA: no window with title containing \"{titleSubstring}\" found.";

                string windowTitle = GetName(root) ?? "(no title)";
                var elements = WalkTree(root, token);
                return FormatDigest(windowTitle, elements, maxChars);
            }
            catch (OperationCanceledException)
            {
                return "UIA: walk timed out — the window's accessibility provider did not respond in time.";
            }
            catch (Exception ex)
            {
                return $"UIA: read failed — {ex.Message}";
            }
        }, token);
    }

    private static AutomationElement? FindRootWindow(string? titleSubstring, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (titleSubstring is null)
        {
            // Foreground window by hwnd.
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return null;
            try { return AutomationElement.FromHandle(hwnd); }
            catch { return null; }
        }

        // Named window: walk top-level children of the desktop.
        try
        {
            var desktop = AutomationElement.RootElement;
            var condition = new PropertyCondition(
                AutomationElement.ControlTypeProperty, ControlType.Window);
            var windows = desktop.FindAll(TreeScope.Children, condition);
            foreach (AutomationElement win in windows)
            {
                ct.ThrowIfCancellationRequested();
                string? name = GetName(win);
                if (name is not null &&
                    name.Contains(titleSubstring, StringComparison.OrdinalIgnoreCase))
                    return win;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* COM errors finding windows */ }
        return null;
    }

    private static List<ElementEntry> WalkTree(AutomationElement root, CancellationToken ct)
    {
        var results = new List<ElementEntry>(64);
        int elementsSeen = 0;
        WalkNode(root, depth: 0, paneTitle: null, results, ref elementsSeen, ct);
        return results;
    }

    private static void WalkNode(
        AutomationElement node,
        int depth,
        string? paneTitle,
        List<ElementEntry> results,
        ref int elementsSeen,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (depth > MaxDepth || elementsSeen >= MaxElements)
            return;

        elementsSeen++;

        ControlType? ct2 = null;
        try { ct2 = node.Current.ControlType; } catch { return; /* COM error on this element */ }

        // Determine pane heading.
        string? myPaneTitle = paneTitle;
        if (PaneTypes.Contains(ct2))
        {
            string? name = GetName(node);
            if (!string.IsNullOrWhiteSpace(name))
                myPaneTitle = name;
        }

        // Extract if it's a meaningful type.
        if (MeaningfulSet.Contains(ct2))
        {
            string? label  = GetName(node);
            string? value  = GetValue(node);
            string typeName = GetTypeName(ct2);
            results.Add(new ElementEntry(typeName, label, value, depth, myPaneTitle));
        }

        // Recurse into children.
        try
        {
            AutomationElement? child = TreeWalker.ContentViewWalker.GetFirstChild(node);
            while (child is not null && elementsSeen < MaxElements)
            {
                ct.ThrowIfCancellationRequested();
                WalkNode(child, depth + 1, myPaneTitle, results, ref elementsSeen, ct);
                try
                {
                    child = TreeWalker.ContentViewWalker.GetNextSibling(child);
                }
                catch { break; }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* COM errors iterating children */ }
    }

    private static string BuildLine(ElementEntry el)
    {
        string type = el.ControlTypeName;
        string? label = TrimText(el.Label);
        string? value = TrimText(el.Value);

        // Avoid lines that are entirely empty.
        if (string.IsNullOrWhiteSpace(label) && string.IsNullOrWhiteSpace(value))
            return string.Empty;

        // Build the tagged line.
        if (!string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(value))
        {
            // For edits: [edit "label"] value
            if (type == "edit" || type == "document" || type == "combobox")
                return $"[{type} \"{Truncate(label, 40)}\"] {Truncate(value, 120)}";
            // For buttons/links with value: prefer label
            return $"[{type}] {Truncate(label, 120)}";
        }

        if (!string.IsNullOrWhiteSpace(label))
            return $"[{type}] {Truncate(label, 120)}";

        // value-only (e.g. plain text elements)
        return $"[{type}] {Truncate(value!, 120)}";
    }

    private static string? GetName(AutomationElement el)
    {
        try
        {
            string n = el.Current.Name;
            return string.IsNullOrWhiteSpace(n) ? null : n.Trim();
        }
        catch { return null; }
    }

    /// <summary>
    /// §12 defense-in-depth: whether the reader should extract VALUE text for an element. Password blanking
    /// must be something THIS READER enforces itself — never merely trusted to the UIA provider (a misbehaving
    /// or buggy provider could otherwise leak a password into recall / read_screen_text / look-at-screen, all
    /// three of which share <see cref="GetValue"/>). Extracted as a pure, testable decision because
    /// <see cref="AutomationElement"/> itself has no headless fake/seam.
    /// </summary>
    internal static bool ShouldExtractValue(bool isPassword) => !isPassword;

    /// <summary>
    /// True if UIA reports this element as a password field. Fails CLOSED (unlike the rest of this file's
    /// fail-open COM-error handling): if we can't confirm an element ISN'T a password field, treat it as one —
    /// a dropped value line costs nothing, a leaked password does.
    /// </summary>
    private static bool IsPasswordElement(AutomationElement el)
    {
        try { return el.Current.IsPassword; }
        catch { return true; }
    }

    private static string? GetValue(AutomationElement el)
    {
        // Enforce password-blanking ourselves before touching ValuePattern/TextPattern at all — see
        // ShouldExtractValue's doc. Name/label extraction (GetName, called separately by the walker) is
        // unaffected: a password field's accessible NAME (its label, e.g. "Password") is not its secret value.
        if (!ShouldExtractValue(IsPasswordElement(el)))
            return null;

        // Try ValuePattern first (edits, combos).
        try
        {
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object? vp) && vp is ValuePattern v)
            {
                string val = v.Current.Value;
                if (!string.IsNullOrWhiteSpace(val))
                    return val.Trim();
            }
        }
        catch { /* COM error */ }

        // Try TextPattern (read-only document text).
        try
        {
            if (el.TryGetCurrentPattern(TextPattern.Pattern, out object? tp) && tp is TextPattern txt)
            {
                string val = txt.DocumentRange.GetText(500);
                if (!string.IsNullOrWhiteSpace(val))
                    return val.Trim();
            }
        }
        catch { /* COM error */ }

        return null;
    }

    private static string GetTypeName(ControlType ct)
    {
        // Map ControlType.Id → a short readable tag.
        if (ct == ControlType.Text)          return "text";
        if (ct == ControlType.Edit)          return "edit";
        if (ct == ControlType.Document)      return "document";
        if (ct == ControlType.ListItem)      return "list-item";
        if (ct == ControlType.Button)        return "button";
        if (ct == ControlType.CheckBox)      return "checkbox";
        if (ct == ControlType.RadioButton)   return "radio";
        if (ct == ControlType.Tab)           return "tab";
        if (ct == ControlType.TabItem)       return "tab-item";
        if (ct == ControlType.Header)        return "header";
        if (ct == ControlType.HeaderItem)    return "header-item";
        if (ct == ControlType.Hyperlink)     return "link";
        if (ct == ControlType.MenuItem)      return "menu-item";
        if (ct == ControlType.StatusBar)     return "statusbar";
        if (ct == ControlType.ToolBar)       return "toolbar";
        if (ct == ControlType.ComboBox)      return "combobox";
        if (ct == ControlType.DataItem)      return "data-item";
        if (ct == ControlType.TreeItem)      return "tree-item";
        return ct.ProgrammaticName.Replace("ControlType.", "").ToLowerInvariant();
    }

    private static string? TrimText(string? s)
    {
        if (s is null) return null;
        s = s.Trim();
        // Normalise interior whitespace runs (tabs, multiple spaces, newlines) to single space.
        var sb = new StringBuilder(s.Length);
        bool lastWasSpace = false;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace) sb.Append(' ');
                lastWasSpace = true;
            }
            else
            {
                sb.Append(c);
                lastWasSpace = false;
            }
        }
        s = sb.ToString().Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "…";

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    // ── additive: element lookup by address (used by UiaActuatorService) ─────

    /// <summary>
    /// Finds a live <see cref="AutomationElement"/> by the given addressing tuple, scoped to the
    /// supplied HWND. This is a PURELY ADDITIVE method — it does not modify any existing read/walk
    /// behavior. Called by <c>UiaActuatorService.ResolveAsync</c> so the actuator does not duplicate
    /// the element-search logic.
    ///
    /// <para>Priority: AutomationId first (most stable); Name+ControlType second; returns null when
    /// neither is found. Rect-fallback is handled at act-time by the actuator.</para>
    /// </summary>
    /// <param name="automationId">Preferred: the element's AutomationId property.</param>
    /// <param name="name">Fallback: the element's Name property.</param>
    /// <param name="controlTypeName">Optional type filter for the name-based search (e.g. "Button").</param>
    /// <param name="hwndScope">HWND to scope the search; zero = use desktop root.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The live <see cref="AutomationElement"/> or null when not found.</returns>
    public Task<AutomationElement?> LookupByAddressAsync(
        string? automationId,
        string? name,
        string? controlTypeName,
        IntPtr hwndScope,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            try
            {
                AutomationElement? root = hwndScope != IntPtr.Zero
                    ? FromHandleSafe(hwndScope)
                    : AutomationElement.RootElement;
                if (root is null) return null;

                // Priority 1: AutomationId.
                if (!string.IsNullOrEmpty(automationId))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var cond = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
                        return root.FindFirst(TreeScope.Descendants, cond);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }

                // Priority 2: Name (+ optional ControlType filter).
                if (!string.IsNullOrEmpty(name))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        Condition searchCond = string.IsNullOrEmpty(controlTypeName)
                            ? new PropertyCondition(AutomationElement.NameProperty, name)
                            : new AndCondition(
                                new PropertyCondition(AutomationElement.NameProperty, name),
                                new PropertyCondition(AutomationElement.ControlTypeProperty,
                                    MapControlType(controlTypeName!)));
                        return root.FindFirst(TreeScope.Descendants, searchCond);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }

                return null;
            }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }, ct);
    }

    private static AutomationElement? FromHandleSafe(IntPtr hwnd)
    {
        try { return AutomationElement.FromHandle(hwnd); }
        catch { return null; }
    }

    private static ControlType MapControlType(string name) => name.ToLowerInvariant() switch
    {
        "button"      => ControlType.Button,
        "checkbox"    => ControlType.CheckBox,
        "combobox"    => ControlType.ComboBox,
        "edit"        => ControlType.Edit,
        "listitem"    => ControlType.ListItem,
        "list-item"   => ControlType.ListItem,
        "menuitem"    => ControlType.MenuItem,
        "menu-item"   => ControlType.MenuItem,
        "radiobutton" => ControlType.RadioButton,
        "radio"       => ControlType.RadioButton,
        "text"        => ControlType.Text,
        "treeitem"    => ControlType.TreeItem,
        "tree-item"   => ControlType.TreeItem,
        "tabitem"     => ControlType.TabItem,
        "tab-item"    => ControlType.TabItem,
        _             => ControlType.Custom,
    };
}
