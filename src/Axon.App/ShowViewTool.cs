using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>
/// A rich visual artifact to render on the Axon canvas: a title + the model's content fragment. A non-null
/// <paramref name="Pin"/> also SAVES the board under that name for instant later recall via <c>show_board</c>
/// (every board is additionally auto-saved as "last").
/// </summary>
public sealed record ViewPayload(string Title, string Html, string? Pin = null);

/// <summary>
/// The <c>show_view</c> tool — Axon's GENERATIVE "show me this properly" surface. The model writes a complete,
/// self-contained HTML document (a news board, a chart, a data table, a comparison, a formatted report) and this
/// renders it in the embedded WebView2 <see cref="CanvasWindow"/>. One flexible primitive covers any layout because
/// the MODEL designs the HTML each time — "pull all the news" → a headline grid; "analyze this and make a chart" →
/// a Chart.js chart; "compare these" → a table. A pure UI bridge (no money/FS/network of its own — it only DISPLAYS
/// HTML the model produced), so it registers without the §12 gate and signals the UI through an injected callback,
/// the same pattern as <c>present_options</c>. <see cref="CloseViewTool"/> dismisses it.
/// </summary>
public sealed class ShowViewTool : ITool
{
    public const string ToolName = "show_view";
    private readonly Action<ViewPayload?> _render;

    public ShowViewTool(Action<ViewPayload?> render)
    {
        ArgumentNullException.ThrowIfNull(render);
        _render = render;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Display a rich visual artifact you generate — a news board, chart, data table, comparison, or " +
                "report — in a window on the user's screen. Use it whenever the user asks to SEE information laid " +
                "out rather than just hear it: \"pull all the news and show me\", \"make a chart of X\", \"show me a " +
                "table comparing Y\". " +
                "PREFERRED: pass 'spec' = a BoardSpec v2 JSON object {v:2, title, mode:\"board\", body:[components], " +
                "sources:{name:{tool,args,bind}}, refresh:{source,intervalSec>=60}}. " +
                "Components (t=): grid, card, stat, table, chart (Chart.js), text (md), list, kv, badge, progress, " +
                "timeline, tabs, image, gallery, input, button, row, candlestick, gauge, heatmap, area. " +
                "For live data (stocks/crypto/weather/fx or any public JSON/CSV API) declare a source using " +
                "data_lookup or web_fetch_data and bind components to it — the board then refreshes itself for free. " +
                "LEGACY: pass 'html' = an ax-* HTML FRAGMENT (NO html/head/style/body) only when spec is not needed. " +
                "Gather REAL data first (web_search/read_url/data_lookup/web_fetch_data/read_file). " +
                "Axon applies its own premium dark design system — do NOT add colors/CSS of your own. " +
                "Build from REAL titles/URLs the tools returned (link headlines to actual articles). " +
                "ALSO speak a one-line summary. Call close_view to dismiss.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "title": { "type": "string", "description": "A short heading for the window (e.g. 'Top news', 'S&P 500 dashboard')." },
                    "spec":  { "type": "object", "description": "BoardSpec v2 {v:2,title,mode,body,sources,refresh,data}. PREFERRED over html for all new boards (enables live data + auto-refresh)." },
                    "html":  { "type": "string", "description": "LEGACY: ax-* HTML fragment (NO html/head/style/body, no own colors — Axon skins it). Use only when spec is not suitable." },
                    "pin":   { "type": "string", "description": "Optional: short stable name (e.g. 'portfolio') to SAVE this board for later recall via show_board." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? html = ReadString(input, "html");
        if (string.IsNullOrWhiteSpace(html))
            return Task.FromResult(ToolResult.Error(toolUseId, "show_view needs 'html' — the document to display."));

        string title = ReadString(input, "title") ?? "Axon";
        string? pin = ReadString(input, "pin");
        _render(new ViewPayload(title.Trim(), html!, string.IsNullOrWhiteSpace(pin) ? null : pin!.Trim()));
        return Task.FromResult(ToolResult.Ok(toolUseId,
            (string.IsNullOrWhiteSpace(pin)
                ? "Displayed it on screen for the user."
                : $"Displayed it on screen and saved it as the '{pin!.Trim()}' board (recall via show_board).") +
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
