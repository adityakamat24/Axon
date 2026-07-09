using System.Text.Json;

namespace Axon.Core;

/// <summary>
/// The five-tier action model (AXON_PRD.md §8). The router pushes every resolved
/// intent to the highest applicable tier; vision is the last resort.
/// </summary>
public enum ToolTier
{
    ReadOnlyPerception = 0, // safe reads (files/processes/windows/stats) — no gate
    KnownSkill = 1,         // a previously approved skill
    AppApi = 2,             // official app/service API (Spotify, Gmail, ...)
    SystemCall = 3,         // direct OS op (filesystem write, process, window)
    Uia = 4,                // UI Automation control invoke
    Vision = 5,             // vision-grounded click/type (slowest, gated)
}

/// <summary>
/// Least-privilege capability scope (AXON_PRD.md §12 layer 1). A tool/skill declares
/// exactly what it may touch; the enforcer + sandbox grant only that, never by trust.
/// </summary>
public sealed record CapabilityScope(
    bool RequiresConfirmation,
    bool SpendsMoney,
    IReadOnlyList<string> FsRead,
    IReadOnlyList<string> FsWrite,
    IReadOnlyList<string> NetHosts,
    bool TouchesUntrustedContent,
    // True when the tool PERSISTS app state (settings/DB) even though it holds no fs/net/money scope — e.g.
    // a read-only-perception-tier tool that saves the user profile or a proactive schedule. Purely additive
    // (default false, so no other descriptor changes) and deliberately NOT part of IsDangerous: such a tool
    // stays non-confirm when the USER invokes it directly (the ask IS the authorization). Its only effect is
    // to bar the tool from autonomous, timer-driven contexts that assume read-only sources — see
    // BoardHost.IsToolReadOnly, which rejects a MutatesState tool as an unattended board source.
    bool MutatesState = false)
{
    /// <summary>A safe read-only scope: no confirmation, no money, no writes, no network.</summary>
    public static CapabilityScope ReadOnly(bool touchesUntrustedContent = false, params string[] fsRead) =>
        new(RequiresConfirmation: false, SpendsMoney: false,
            FsRead: fsRead, FsWrite: Array.Empty<string>(), NetHosts: Array.Empty<string>(),
            TouchesUntrustedContent: touchesUntrustedContent);

    /// <summary>True if this scope can have a consequence that must pass the §12 gate.</summary>
    public bool IsDangerous => SpendsMoney || FsWrite.Count > 0;
}

/// <summary>What a tool advertises to the model and to the safety harness.</summary>
/// <remarks>
/// <paramref name="DeferLoading"/> opts the tool out of the cached tools+system prefix: when true the
/// tool definition is sent with <c>defer_loading:true</c> and is loaded by the model on demand via the
/// server-side tool-search tool (AXON_PRD.md §3.4 — token control). Additive trailing default keeps every
/// existing construction (and all the offline tests that build descriptors positionally) compiling
/// unchanged. The MCP bridge sets it true so a large external tool catalog does not bloat every request;
/// built-in hot tools leave it false so they stay immediately available.
/// </remarks>
public sealed record ToolDescriptor(
    string Name,
    string Description,
    JsonElement InputSchema,
    ToolTier Tier,
    CapabilityScope Scope,
    bool DisableParallel = false,
    bool DeferLoading = false);

/// <summary>
/// The result of running a tool. <see cref="ContentIsUntrusted"/> marks output that
/// came from outside the user (file bodies, clipboard, later web/email) and therefore
/// must be routed through the untrusted-content reader, never straight into the
/// privileged context (AXON_PRD.md §12 layer 5).
/// </summary>
public sealed record ToolResult(string ToolUseId, bool IsError, string Content, bool ContentIsUntrusted)
{
    public static ToolResult Ok(string toolUseId, string content, bool untrusted = false) =>
        new(toolUseId, IsError: false, content, untrusted);

    public static ToolResult Error(string toolUseId, string message) =>
        new(toolUseId, IsError: true, message, ContentIsUntrusted: false);
}

/// <summary>A callable capability. Built-in tools and (later) approved skills implement this.</summary>
public interface ITool
{
    ToolDescriptor Descriptor { get; }
    Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default);
}

/// <summary>
/// An optional refinement of the §12 confirmation gate (AXON_PRD.md §12 layer 3): a tool that decides
/// <em>per invocation</em> whether it needs the human-in-the-loop dialog, overriding the static
/// <see cref="CapabilityScope.RequiresConfirmation"/> on its <see cref="ToolDescriptor"/>.
///
/// <para>The orchestrator's gate pipeline asks <see cref="RequiresConfirmation"/> when a tool implements
/// this interface and falls back to the static descriptor flag otherwise. This lets a tool stay
/// silent for benign inputs and still gate the dangerous ones — e.g. <c>write_file</c> confirms only
/// when it would OVERWRITE an existing file, not when creating a brand-new one. The decision is advisory
/// to the gate ONLY; every other layer (scope, spend, audit, untrusted isolation) is unchanged, and a
/// tool that does not implement this interface keeps the exact static behavior.</para>
/// </summary>
public interface IConditionalConfirmation
{
    /// <summary>
    /// True if THIS invocation (with the given parsed input) must pass the confirmation gate. Returning
    /// false skips the dialog for this call only; it does not weaken any other gate. Implementations must
    /// be tolerant of malformed input (fail toward requiring confirmation on doubt).
    ///
    /// <para>The call is allowed to perform READ-ONLY preparation toward the confirmation decision — for
    /// example a tier-5 vision tool may capture + ground the screen and show a non-destructive target
    /// preview on the overlay so the human sees exactly where the action will land BEFORE the dialog. It
    /// MUST NOT perform the irreversible action itself: that happens only in
    /// <see cref="ITool.ExecuteAsync"/>, and only after this gate has been approved. The decision is
    /// advisory to the confirmation layer ONLY; every other layer (scope, spend, audit, untrusted
    /// isolation) is unchanged, and a tool that does not implement this interface keeps the exact static
    /// behavior of its <see cref="CapabilityScope.RequiresConfirmation"/> flag.</para>
    /// </summary>
    Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default);
}

/// <summary>
/// An optional refinement of the §12 confirmation gate (C3c trust ladder): a tool whose confirmation
/// dialog can offer a "trust this pairing for the rest of the session" checkbox. Only the Tier-4 UIA
/// actuation tools implement this today — <see cref="SessionTrustKey"/> returns the (processName, verb)
/// pair THIS invocation would grant if the user checks the box, or null when no such grant makes sense
/// for this call (e.g. no foreground window resolved, so there is nothing stable to key on).
///
/// <para>Purely advisory to the confirmation UI: a tool that does not implement this interface, or one
/// that returns null, simply never offers the checkbox. It does not change scope, spend, audit, or
/// execution in any way.</para>
/// </summary>
public interface ISessionTrustable
{
    /// <summary>The (processName, verb) key this invocation would trust, or null if unavailable.
    /// Must be tolerant of malformed/unresolved input (return null rather than throw).</summary>
    (string ProcessName, string Verb)? SessionTrustKey(JsonElement input);

    /// <summary>
    /// Commits the grant <see cref="SessionTrustKey"/> described for THIS invocation. Called by the
    /// orchestrator — on its OWN async flow, never from the confirmation UI thread — only after the gate
    /// resolved APPROVED and the dialog's checkbox was checked. Implementations own which
    /// <c>SessionTrust</c> instance they write to (so a test-injected instance stays isolated from the
    /// process-wide <see cref="SessionTrust.Instance"/>). No-op if no key is available for this input.
    /// </summary>
    void GrantSessionTrust(JsonElement input);
}

/// <summary>
/// A tool that, in addition to its text <c>tool_result</c>, produced an image to attach to the
/// follow-up user turn (AXON_PRD.md §8 tier 5 — vision). The orchestrator, after a tool executes,
/// asks an <see cref="IImageProducingTool"/> for the image keyed by the same <c>tool_use</c> id and,
/// if one is available, appends it as a <see cref="TurnImage"/> into the SAME follow-up user turn that
/// carries the tool_result — so the model sees the picture alongside the tool_result it answers.
/// </summary>
public interface IImageProducingTool
{
    /// <summary>
    /// Tries to hand back the image this tool produced for the given <paramref name="toolUseId"/>. Returns
    /// true and sets <paramref name="image"/> when an image is available; false otherwise (the tool runs but
    /// produced no image, e.g. capture failed). Implementations must be side-effect-free beyond consuming
    /// their own stashed entry and tolerant of an unknown id (return false).
    /// </summary>
    bool TryTakeImage(string toolUseId, out TurnImage image);
}

/// <summary>
/// The set of tools exposed to the model. The implementation REFUSES to register a
/// dangerous tool (spends money / writes files) until <see cref="ISafetyReadiness"/>
/// confirms the gate + audit log + sandbox are present and passing — the §12 invariant
/// enforced in code, not merely by build order.
/// </summary>
public interface IToolRegistry
{
    /// <summary>Descriptors in a STABLE order so the cached tools+system prefix stays valid.</summary>
    IReadOnlyList<ToolDescriptor> Descriptors { get; }
    bool TryGet(string name, out ITool tool);
    void Register(ITool tool);

    /// <summary>
    /// Replaces an already-registered tool of the same name IN PLACE (at its existing position), so a skill
    /// the user EDITS swaps its live implementation without changing registration order (prompt-cache
    /// stability). Runs the same least-privilege + dangerous-tool-readiness checks as <see cref="Register"/>.
    /// If no tool of that name is registered yet, it is appended (equivalent to <see cref="Register"/>).
    /// </summary>
    void Replace(ITool tool);

    /// <summary>
    /// Removes the tool with this name from the registry, so a DELETED skill is no longer callable this
    /// session. No-op if no tool of that name is registered. Removing a tool shifts registration order (a
    /// one-time prompt-cache miss next turn), which is acceptable for the rare delete case.
    /// </summary>
    void Remove(string name);
}

/// <summary>
/// Tier seam (AXON_PRD.md §8). M1 runs only the read-only perception tier; tiers 2–5
/// (skill, app API, system call, UIA, vision) plug in here in later milestones.
/// </summary>
public interface IExecutor
{
    ToolTier Tier { get; }
    bool CanHandle(ToolDescriptor descriptor);
    Task<ToolResult> ExecuteAsync(ITool tool, string toolUseId, JsonElement input, CancellationToken ct = default);
}

/// <summary>
/// Reports whether dangerous (money/write/skill-exec) tools may be enabled. The tool
/// registry consults this before registering any dangerous tool.
/// </summary>
public interface ISafetyReadiness
{
    bool DangerousToolsEnabled { get; }
    string? BlockReason { get; }
}

/// <summary>
/// The tier-5 ACTUATION seam (AXON_PRD.md §8 tier 5 — vision): synthesizes real mouse/keyboard input
/// via Win32 <c>SendInput</c>. This is the ONLY component that moves the cursor, clicks, types, or
/// scrolls on the user's behalf, and it does so ONLY after the §12 gate (ground → show target →
/// confirm) has approved — the vision act tools call it from <see cref="ITool.ExecuteAsync"/>, never
/// before confirmation. Coordinates are PHYSICAL screen pixels on the Windows virtual desktop (the same
/// space as <see cref="PhysicalPoint"/> / <c>GetCursorPos</c>), so a grounded
/// <see cref="PhysicalPoint"/> feeds straight in with no DPI conversion (absolute moves are
/// DPI-independent). The interface is tiny and fully recordable so an offline test can prove the gate
/// without injecting any real input.
/// </summary>
public interface IInputInjector
{
    /// <summary>Moves the cursor to the physical-pixel point (no click).</summary>
    void MoveTo(int physX, int physY);

    /// <summary>Moves the cursor to the physical-pixel point and performs a single left click there.</summary>
    void Click(int physX, int physY);

    /// <summary>Types <paramref name="text"/> as Unicode characters at the current keyboard focus.</summary>
    void TypeText(string text);

    /// <summary>
    /// Presses a key chord at the current focus, e.g. <c>"Enter"</c>, <c>"Ctrl+S"</c>, <c>"Alt+F4"</c>.
    /// Modifiers (Ctrl/Alt/Shift/Win) are held while the final key is tapped, then released.
    /// </summary>
    void PressKey(string keys);

    /// <summary>
    /// Scrolls the wheel at the current cursor position. <paramref name="direction"/> is one of
    /// <c>"up"</c>/<c>"down"</c>/<c>"left"</c>/<c>"right"</c>; <paramref name="amount"/> is the number of
    /// wheel notches (clamped to a sane range).
    /// </summary>
    void Scroll(string direction, int amount);
}
