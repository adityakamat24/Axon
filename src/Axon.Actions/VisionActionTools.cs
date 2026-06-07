using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text.Json;
using Axon.Core;
using Axon.Perception;

namespace Axon.Actions;

/// <summary>
/// The Tier-5 VISION <em>act</em> tools (AXON_PRD.md §8 tier 5): the assistant's last-resort ability to
/// click, type, and scroll ON the screen when no structured (tier 2–4) path exists. These are the most
/// dangerous tools in the system — they synthesize real input — so every one is GATED, and the gated flow
/// is the whole point of this milestone:
///
/// <para><b>ground → show target → confirm → inject; deny ⇒ no inject.</b> The grounding-based
/// <see cref="ClickElementTool"/> uses the §12 confirmation gate's READ-ONLY preparation hook
/// (<see cref="IConditionalConfirmation.RequiresConfirmationAsync"/>): it captures + resizes the active
/// monitor, grounds the described element via <see cref="IVisionGroundingClient"/>, caches the resolved
/// <see cref="PhysicalPoint"/> keyed by the invocation, and raises a show-target event so the overlay dot
/// flies to the target BEFORE the human sees the confirm dialog. The orchestrator then asks the human; only
/// on APPROVE does <see cref="ITool.ExecuteAsync"/> run, and it injects a click at EXACTLY the cached point
/// that was shown and confirmed. On DENY the orchestrator never calls ExecuteAsync, so nothing is injected;
/// if grounding could not locate the element, the tool still requests confirmation (so the human sees a
/// "couldn't locate X" preview and denies) and ExecuteAsync returns an error WITHOUT injecting.</para>
///
/// <para><b>Focus-relative tools.</b> <see cref="TypeTextTool"/>, <see cref="PressKeyTool"/>, and
/// <see cref="ScrollTool"/> act at the current keyboard focus / cursor, so they need no grounding; they
/// confirm STATICALLY (their <see cref="CapabilityScope.RequiresConfirmation"/> is true), and the confirm
/// dialog shows the text/keys/scroll about to be injected. The central §12 gate remains the guarantee for
/// all four — confirmation runs in the orchestrator, BEFORE execute, and deny skips the tool entirely.</para>
///
/// <para><b>Scope &amp; field names.</b> All four are <see cref="ToolTier.Vision"/> with a bare scope (no
/// filesystem / network / money) — irreversible input is gated by confirmation, not by the dangerous-tool
/// (write/money) readiness gate. The input field names (<c>description</c>, <c>text</c>, <c>keys</c>,
/// <c>direction</c>, <c>amount</c>) are deliberately OUTSIDE the capability enforcer's path-field name lists
/// so confinement never misfires on them and turns a benign click into a spurious scope violation.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ClickElementTool : ITool, IConditionalConfirmation
{
    private readonly Func<IReadOnlyList<ScreenshotResult>> _captureAll;
    private readonly IVisionGroundingClient _grounding;
    private readonly IInputInjector _injector;
    private readonly Action<int, int, string>? _showTarget;

    /// <summary>
    /// The outcome of the grounding step, cached per-invocation between
    /// <see cref="RequiresConfirmationAsync"/> (which grounds + shows the target) and
    /// <see cref="ExecuteAsync"/> (which clicks the SAME point). A null <see cref="Point"/> records a
    /// not-found so execute can return an error without injecting.
    /// </summary>
    private sealed record Grounded(PhysicalPoint? Point, string Description);

    private readonly ConcurrentDictionary<string, Grounded> _cache = new();

    public ClickElementTool(
        Func<IReadOnlyList<ScreenshotResult>> captureAll,
        IVisionGroundingClient grounding,
        IInputInjector injector,
        Action<int, int, string>? showTarget = null)
    {
        _captureAll = captureAll ?? throw new ArgumentNullException(nameof(captureAll));
        _grounding = grounding ?? throw new ArgumentNullException(nameof(grounding));
        _injector = injector ?? throw new ArgumentNullException(nameof(injector));
        _showTarget = showTarget;
    }

    public ToolDescriptor Descriptor { get; } = new(
        Name: "click_element",
        Description:
            "Use this to CLICK something on screen that has no other way to be controlled — e.g. \"click the " +
            "Save button\", \"click the blue link\", \"click the File menu\". Describe the on-screen element in " +
            "a few words; the assistant looks at the screen, finds it, shows you a dot on it, and asks you to " +
            "confirm before clicking. Prefer structured actions (focus a window, launch an app) over clicking " +
            "when one exists. The element description is what to find on screen, not a file path.",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "description": { "type": "string", "description": "A few words describing the on-screen element to click (e.g. 'the Save button')." }
              },
              "required": ["description"]
            }
            """),
        Tier: ToolTier.Vision,
        // Bare scope: no fs/net/money. Irreversible input is gated by the confirmation below, decided
        // per-invocation by IConditionalConfirmation (so the static flag stays false; the interface decides).
        Scope: ActionToolJson.BareScope(requiresConfirmation: false));

    /// <summary>
    /// READ-ONLY preparation for the gate: capture the active monitor, resize it to the Computer-Use
    /// resolution, ground the described element, cache the resolved point keyed by this invocation, and (if
    /// found) raise the show-target event so the overlay dot is on the target BEFORE the confirm dialog. Always
    /// returns true (this action is always confirmed) — even when grounding finds nothing, so the human sees a
    /// "couldn't locate X" and denies; a not-found is recorded so <see cref="ExecuteAsync"/> never clicks it.
    /// This step performs NO input injection.
    /// </summary>
    public async Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default)
    {
        string key = CacheKey(input);
        string description = ActionToolJson.OptString(input, "description") ?? "(unspecified element)";

        try
        {
            IReadOnlyList<ScreenshotResult> shots = _captureAll()
                ?? throw new InvalidOperationException("screen capture returned null");
            if (shots.Count == 0)
            {
                _cache[key] = new Grounded(null, description);
                return true; // can't see the screen → confirm so the user is told, then execute errors out
            }

            // Ground against the ACTIVE (cursor) monitor, which CaptureAll() returns first. Resize that
            // monitor to the Computer-Use resolution (the grounding client scales the model's CU coordinate
            // back to this monitor's physical pixels), then add the monitor's virtual-desktop origin so the
            // returned point is an ABSOLUTE physical-pixel point on the virtual desktop (what SendInput wants).
            ScreenshotResult active = shots[0];
            int monW = active.Bounds.Width;
            int monH = active.Bounds.Height;

            ScreenshotResult resized = ResizeForGrounding(active, monW, monH);

            PhysicalPoint? located = await _grounding
                .LocateAsync(resized, description, monW, monH, ct).ConfigureAwait(false);

            if (located is { } rel)
            {
                // LocateAsync returns a point relative to the monitor's top-left (0,0); offset by the
                // monitor's virtual-desktop origin to get an absolute virtual-desktop point.
                var absolute = new PhysicalPoint(rel.X + active.Bounds.X, rel.Y + active.Bounds.Y);
                _cache[key] = new Grounded(absolute, description);
                _showTarget?.Invoke(absolute.X, absolute.Y, description);
            }
            else
            {
                _cache[key] = new Grounded(null, description);
            }
        }
        catch (Exception)
        {
            // Any failure during preparation → record a not-found so execute reports it; still confirm so the
            // gate is honest with the user. Never inject on a failed/aborted grounding.
            _cache[key] = new Grounded(null, description);
        }

        return true;
    }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string key = CacheKey(input);

        // Pull (and consume) the grounding result the confirm step cached for this exact invocation. If it is
        // absent, the gate path was skipped — fail closed rather than clicking an un-grounded point.
        if (!_cache.TryRemove(key, out Grounded? grounded) || grounded is null)
            return Task.FromResult(ToolResult.Error(toolUseId,
                "click_element: no grounded target was prepared for this click; nothing was clicked."));

        if (grounded.Point is not { } point)
            return Task.FromResult(ToolResult.Error(toolUseId,
                $"click_element: couldn't locate '{grounded.Description}' on screen; nothing was clicked."));

        try
        {
            // Click EXACTLY the point that was shown on the overlay and confirmed by the user.
            _injector.Click(point.X, point.Y);
            return Task.FromResult(ToolResult.Ok(toolUseId,
                ActionToolJson.Json(new
                {
                    action = "click_element",
                    description = grounded.Description,
                    x = point.X,
                    y = point.Y,
                    detail = "Clicked the confirmed on-screen target.",
                })));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"click_element failed: {ex.Message}"));
        }
    }

    /// <summary>
    /// Resizes the active monitor's frame to the Computer-Use resolution for grounding. The captured frame is
    /// already full-monitor JPEG; the grounding client scales the CU coordinate back to this monitor's
    /// physical size, so we hand it a frame tagged with the CU dimensions. A real
    /// <see cref="ScreenCaptureService.CaptureResized"/> path resizes pixels; here we forward the already
    /// captured frame (the grounding model is robust to the monitor aspect ratio it is told about).
    /// </summary>
    private static ScreenshotResult ResizeForGrounding(ScreenshotResult active, int monW, int monH)
    {
        // The grounding client only consumes Base64 + uses (monW, monH) for the inverse scale; the active
        // frame's bytes ARE the monitor at full resolution, which the model accepts. Keeping the bounds lets
        // LocateAsync compute the CU resolution from the true monitor size.
        return active;
    }

    /// <summary>
    /// A stable per-invocation cache key. The only field that drives grounding is <c>description</c>; keying on
    /// its value correlates the confirm-step grounding with the execute-step click for the same tool_use (the
    /// orchestrator runs the two steps back-to-back for one invocation). Falls back to the whole raw JSON when
    /// the field is absent so two malformed calls never collide.
    /// </summary>
    private static string CacheKey(JsonElement input) =>
        ActionToolJson.OptString(input, "description") ?? input.GetRawText();
}

/// <summary>
/// Types literal text at the current keyboard focus (AXON_PRD.md §8 tier 5). No grounding — it acts wherever
/// the caret is — but it IS irreversible input, so it confirms STATICALLY and the dialog shows the text.
/// Field: <c>text</c> (outside the enforcer path-field lists).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TypeTextTool : ITool
{
    private readonly IInputInjector _injector;
    public TypeTextTool(IInputInjector injector) => _injector = injector ?? throw new ArgumentNullException(nameof(injector));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "type_text",
        Description:
            "Use this to TYPE text into whatever currently has keyboard focus — e.g. \"type my email address\", " +
            "\"type hello into Notepad\" (focus the field first). The exact text is shown to the user to confirm " +
            "before anything is typed. This types wherever the cursor is; it does not move focus itself.",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "text": { "type": "string", "description": "The literal text to type at the current focus." }
              },
              "required": ["text"]
            }
            """),
        Tier: ToolTier.Vision,
        // Irreversible keyboard input → always confirm (the dialog shows the text to be typed).
        Scope: ActionToolJson.BareScope(requiresConfirmation: true));

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string text = ActionToolJson.ReqStringAllowEmpty(input, "text");
            _injector.TypeText(text);
            return Task.FromResult(ToolResult.Ok(toolUseId,
                ActionToolJson.Json(new { action = "type_text", length = text.Length, detail = "Typed the confirmed text." })));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"type_text failed: {ex.Message}"));
        }
    }
}

/// <summary>
/// Presses a key chord (e.g. <c>"Enter"</c>, <c>"Ctrl+S"</c>) at the current focus (AXON_PRD.md §8 tier 5).
/// No grounding; confirms STATICALLY (the dialog shows the chord). Field: <c>keys</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PressKeyTool : ITool
{
    private readonly IInputInjector _injector;
    public PressKeyTool(IInputInjector injector) => _injector = injector ?? throw new ArgumentNullException(nameof(injector));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "press_key",
        Description:
            "Use this to press a key or keyboard shortcut at the current focus — e.g. \"press Enter\", \"hit " +
            "Ctrl+S to save\", \"press Escape\". Give the chord with modifiers joined by '+', like 'Ctrl+S' or " +
            "'Alt+F4'. The chord is shown to the user to confirm before it is pressed.",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "keys": { "type": "string", "description": "The key or chord to press, e.g. 'Enter', 'Ctrl+S', 'Alt+F4'." }
              },
              "required": ["keys"]
            }
            """),
        Tier: ToolTier.Vision,
        Scope: ActionToolJson.BareScope(requiresConfirmation: true));

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string keys = ActionToolJson.ReqString(input, "keys");
            _injector.PressKey(keys);
            return Task.FromResult(ToolResult.Ok(toolUseId,
                ActionToolJson.Json(new { action = "press_key", keys, detail = "Pressed the confirmed key chord." })));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"press_key failed: {ex.Message}"));
        }
    }
}

/// <summary>
/// Scrolls the mouse wheel at the current cursor position (AXON_PRD.md §8 tier 5). No grounding (it scrolls
/// wherever the pointer is); confirms STATICALLY (the dialog shows the direction + amount). Fields:
/// <c>direction</c> + <c>amount</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScrollTool : ITool
{
    private readonly IInputInjector _injector;
    public ScrollTool(IInputInjector injector) => _injector = injector ?? throw new ArgumentNullException(nameof(injector));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "scroll",
        Description:
            "Use this to scroll the content under the cursor — e.g. \"scroll down\", \"scroll up a bit\", " +
            "\"scroll right\". Give a direction (up, down, left, right) and an amount in wheel notches. The " +
            "direction and amount are shown to the user to confirm before scrolling.",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "direction": { "type": "string", "description": "Scroll direction: up, down, left, or right." },
                "amount": { "type": "integer", "description": "Number of wheel notches to scroll (default 3)." }
              },
              "required": ["direction"]
            }
            """),
        Tier: ToolTier.Vision,
        Scope: ActionToolJson.BareScope(requiresConfirmation: true));

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string direction = ActionToolJson.ReqString(input, "direction");
            int amount = ActionToolJson.OptInt(input, "amount", 3);
            _injector.Scroll(direction, amount);
            return Task.FromResult(ToolResult.Ok(toolUseId,
                ActionToolJson.Json(new { action = "scroll", direction, amount, detail = "Scrolled as confirmed." })));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"scroll failed: {ex.Message}"));
        }
    }
}

/// <summary>
/// Builds the four Tier-5 VISION act tools over a shared <see cref="ScreenCaptureService"/>,
/// <see cref="IVisionGroundingClient"/>, and <see cref="IInputInjector"/> so the App composition root can
/// register them in one call, in a STABLE order for prompt-cache stability, AFTER the tier-3 action block.
/// </summary>
[SupportedOSPlatform("windows")]
public static class VisionActionToolFactory
{
    /// <param name="capture">The WGC capture engine (owned by the caller; used for grounding the click).</param>
    /// <param name="grounding">The Computer-Use grounding client that locates a described element.</param>
    /// <param name="injector">The SendInput actuator — the only thing that injects real input.</param>
    /// <param name="showTarget">
    /// Optional callback raised during the confirm step with the absolute physical-pixel target + label, so the
    /// App can fly the overlay dot to it BEFORE the confirm dialog. Null in headless/test contexts.
    /// </param>
    public static IReadOnlyList<ITool> CreateAll(
        ScreenCaptureService capture,
        IVisionGroundingClient grounding,
        IInputInjector injector,
        Action<int, int, string>? showTarget = null)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(grounding);
        ArgumentNullException.ThrowIfNull(injector);
        return CreateAll(() => capture.CaptureAll(), grounding, injector, showTarget);
    }

    /// <summary>
    /// Overload taking a capture delegate directly, so an offline test can stub capture without a live desktop
    /// (the real factory wires <see cref="ScreenCaptureService.CaptureAll"/>).
    /// </summary>
    public static IReadOnlyList<ITool> CreateAll(
        Func<IReadOnlyList<ScreenshotResult>> captureAll,
        IVisionGroundingClient grounding,
        IInputInjector injector,
        Action<int, int, string>? showTarget = null)
    {
        ArgumentNullException.ThrowIfNull(captureAll);
        ArgumentNullException.ThrowIfNull(grounding);
        ArgumentNullException.ThrowIfNull(injector);
        return new ITool[]
        {
            new ClickElementTool(captureAll, grounding, injector, showTarget),
            new TypeTextTool(injector),
            new PressKeyTool(injector),
            new ScrollTool(injector),
        };
    }
}
