using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>
/// A rich visual artifact to render on the Axon canvas: a title + the model's content fragment. A non-null
/// <paramref name="Pin"/> also SAVES the board under that name for instant later recall via <c>show_board</c>
/// (every board is additionally auto-saved as "last"). <paramref name="IsWidget"/> = true means route to a
/// floating WidgetWindow (pin is required for widgets).
/// </summary>
public sealed record ViewPayload(string Title, string Html, string? Pin = null, string? SpecJson = null, bool IsWidget = false);

/// <summary>
/// The <c>show_view</c> tool — Axon's GENERATIVE "show me this properly" surface. Supports both the legacy
/// HTML fragment path (<c>html</c>) and the new BoardSpec v2 path (<c>spec</c>). The spec path supports live
/// data sources, auto-refresh, Chart.js charts, and a full component library. A pure UI bridge (no money/FS/network),
/// so it registers without the §12 gate. <see cref="CloseViewTool"/> dismisses it.
/// </summary>
public sealed class ShowViewTool : ITool
{
    public const string ToolName = "show_view";
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    /// <summary>Creates a ShowViewTool without live BoardHost wiring (legacy/test path).</summary>
    public ShowViewTool(Action<ViewPayload?> render) : this(render, null) { }

    /// <summary>Creates a ShowViewTool with a real <see cref="BoardHost"/> for live source wiring.</summary>
    public ShowViewTool(Action<ViewPayload?> render, BoardHost? boardHost)
    {
        ArgumentNullException.ThrowIfNull(render);
        _render = render;
        _boardHost = boardHost;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Display a rich visual board or app on screen. ALWAYS prefer 'spec' over 'html'. " +
                "Include a chart component whenever the data is numeric, time-series, or comparative. " +
                "spec={v:2,title,mode:\"board\"|\"widget\"|\"app\",body:[components],sources:{name:{tool,args,bind}},refresh:{source,intervalSec>=60}}. " +
                "Components (t=): grid,card,stat,table,chart(Chart.js),text(md),list,kv,badge,progress,timeline,tabs,image,gallery,input,button,row,html. " +
                "sources+refresh make boards LIVE (auto-refresh every N≥60s) without further model calls. " +
                "Actions: {route:\"tool\",source} run a source; {route:\"message\",text} post a message; {route:\"context\",text} inject context; {route:\"open\",url} open url. " +
                "mode=app: appHtml gets a sandboxed iframe (no network/storage; postMessage only). " +
                "mode=widget+pin: floating always-on-top widget. " +
                "Errors are returned as the tool result — self-correct and retry. " +
                "Legacy: pass 'html' = an ax-* HTML fragment (NO html/head/style/body) when spec is not needed. " +
                "Always speak a one-line summary. close_view to dismiss.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "title": { "type": "string", "description": "A short heading for the window." },
                    "html":  { "type": "string", "description": "Legacy: ax-* HTML fragment (no html/head/body). Ignored when spec is provided." },
                    "spec":  { "type": "object", "description": "BoardSpec v2 object {v:2,title,mode,body,sources,refresh,data,appHtml}. Preferred over html for all new boards." },
                    "pin":   { "type": "string", "description": "Short stable name to SAVE the board (e.g. 'portfolio'). Recall later via show_board." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? pin = ReadString(input, "pin");
        string? pinTrimmed = string.IsNullOrWhiteSpace(pin) ? null : pin!.Trim();
        string boardId = string.IsNullOrWhiteSpace(pinTrimmed) ? SqliteBoardStore.LastBoard : pinTrimmed!;

        // ── spec path ─────────────────────────────────────────────────────────────
        if (input.ValueKind == JsonValueKind.Object &&
            input.TryGetProperty("spec", out var specEl) &&
            specEl.ValueKind == JsonValueKind.Object)
        {
            string specJson = specEl.GetRawText();
            var validation = BoardSpec.Validate(specJson);
            if (!validation.Ok)
            {
                string errList = string.Join("; ", validation.Errors);
                return Task.FromResult(ToolResult.Error(toolUseId,
                    $"BoardSpec validation failed — fix these errors and retry: {errList}"));
            }

            // Determine title: spec.title takes precedence; fall back to outer title param.
            string specTitle = "Axon";
            if (specEl.TryGetProperty("title", out var stEl) && stEl.ValueKind == JsonValueKind.String)
                specTitle = stEl.GetString()!.Trim();
            else if (ReadString(input, "title") is { } t && !string.IsNullOrWhiteSpace(t))
                specTitle = t.Trim();

            // Determine mode.
            string mode = "board";
            if (specEl.TryGetProperty("mode", out var mEl) && mEl.ValueKind == JsonValueKind.String)
                mode = mEl.GetString() ?? "board";

            string html = CanvasTemplateSpec.BuildSpec(specTitle, specJson, mode);

            // Wire the real BoardRuntime via BoardHost (if available). The host validates the
            // isReadOnly predicate at construction and throws on confirmation-tier sources.
            if (_boardHost is not null)
            {
                try
                {
                    _boardHost.CreateAndRegister(boardId, specJson, null);
                }
                catch (ArgumentException ex)
                {
                    // A source declared a non-read-only tool — board spec is valid but sources are forbidden.
                    return Task.FromResult(ToolResult.Error(toolUseId,
                        $"Board source rejected by security policy: {ex.Message}"));
                }
                catch
                {
                    // Non-fatal — board still renders, just without live sources.
                }
            }
            else
            {
                // No BoardHost (test or legacy path) — register a no-op runtime so update_view can find the board.
                try
                {
                    BoardRuntimeRegistry.Remove(boardId);
                    static Task<string> noopRunner(string _, JsonElement? __, CancellationToken ___) =>
                        Task.FromResult("{}");
                    static bool noopPredicate(string _) => true;
                    var runtime = new BoardRuntime(specJson, null, noopRunner, noopPredicate, _ => { });
                    BoardRuntimeRegistry.Set(boardId, runtime);
                }
                catch { /* non-fatal */ }
            }

            bool isWidget = string.Equals(mode, "widget", StringComparison.OrdinalIgnoreCase);
            // Widget mode requires a pin name (widgets need a stable identity for restore + bounds).
            if (isWidget && pinTrimmed is null)
                return Task.FromResult(ToolResult.Error(toolUseId,
                    "mode=widget requires a 'pin' name (e.g. pin='weather'). Add a pin and retry."));

            _render(new ViewPayload(specTitle, html, pinTrimmed, specJson, IsWidget: isWidget));
            string displayVerb = isWidget ? "Pinned the widget" : "Displayed the board";
            return Task.FromResult(ToolResult.Ok(toolUseId,
                (pinTrimmed is null
                    ? $"{displayVerb} on screen."
                    : $"{displayVerb} as '{pinTrimmed}' (recall via show_board).") +
                " Briefly summarize it aloud."));
        }

        // ── html path (legacy, 100% back-compatible) ──────────────────────────────
        string? html2 = ReadString(input, "html");
        if (string.IsNullOrWhiteSpace(html2))
            return Task.FromResult(ToolResult.Error(toolUseId,
                "show_view needs either 'spec' (BoardSpec v2 object) or 'html' (ax-* fragment)."));

        string titleFallback = ReadString(input, "title") ?? "Axon";
        _render(new ViewPayload(titleFallback.Trim(), html2!, pinTrimmed));
        return Task.FromResult(ToolResult.Ok(toolUseId,
            (pinTrimmed is null
                ? "Displayed it on screen for the user."
                : $"Displayed it on screen and saved it as the '{pinTrimmed}' board (recall via show_board).") +
            " Briefly summarize it aloud; they can read the rest in the window."));
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}

/// <summary>The <c>close_view</c> tool — hides the Axon canvas opened by <see cref="ShowViewTool"/> (voice "close that").</summary>
public sealed class CloseViewTool : ITool
{
    public const string ToolName = "close_view";
    private readonly Action<ViewPayload?> _render;

    public CloseViewTool(Action<ViewPayload?> render)
    {
        ArgumentNullException.ThrowIfNull(render);
        _render = render;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Hide/close the on-screen artifact window opened by show_view — when the user says \"close that\", " +
                "\"hide the dashboard\", \"get rid of it\", or similar.",
            InputSchema: JsonDocument.Parse("""{ "type": "object", "properties": {} }""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        _render(null);
        return Task.FromResult(ToolResult.Ok(toolUseId, "Closed the view."));
    }
}
