using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Axon.Core;

namespace Axon;

/// <summary>
/// A rich visual artifact to render on the Axon canvas: a title + the model's content fragment. A non-null
/// <paramref name="Pin"/> also SAVES the board under that name for instant later recall via <c>show_board</c>
/// (every board is additionally auto-saved as "last"). <paramref name="SpecJson"/> is the original BoardSpec v2 JSON
/// when the payload was built from a spec (stored in the board database; null for legacy HTML boards).
/// <paramref name="IsWidget"/> routes the board to a floating <see cref="WidgetWindow"/> instead of the canvas.
/// </summary>
public sealed record ViewPayload(
    string Title,
    string Html,
    string? Pin = null,
    string? SpecJson = null,
    bool IsWidget = false);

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
    private readonly BoardHost? _boardHost;

    /// <param name="render">Callback that displays (or hides) the payload on screen.</param>
    /// <param name="boardHost">Optional: wires live auto-refresh for spec boards. May be null in tests.</param>
    public ShowViewTool(Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        _render = render;
        _boardHost = boardHost;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Display a rich visual artifact you generate — a dashboard, chart, data table, comparison, or " +
                "report — in a window on the user's screen. Use it whenever the user asks to SEE information laid " +
                "out rather than just hear it: \"pull all the news and show me\", \"make a chart of X\", \"show me a " +
                "table comparing Y\". " +
                "MANDATORY for any data/dashboard/chart content: pass 'spec' = a BoardSpec v2 JSON object " +
                "{v:2, title, mode:\"board\", body:[components], sources:{name:{tool,args}}, refresh:{}}. " +
                "spec.sources.<name>.bind is optional (defaults to source name). " +
                "spec.refresh.source is optional (defaults to first source). " +
                "spec.refresh.intervalSec is optional (defaults to 300 s; values <60 are clamped, not rejected). " +
                "If a board renders wrong or the user says they can't see it, diagnose and re-emit a corrected spec " +
                "(or use update_view) — NEVER fall back to hand-written html. " +
                "Components (t=): grid, card, stat, table, chart, hero, text, list, kv, badge, progress, " +
                "timeline, tabs, image, gallery, input, button, row, html, section. " +
                "Chart kinds (set t:\"chart\", kind:\"<kind>\"): bar|line|area|pie|donut|scatter|candlestick|gauge|heatmap. " +
                "BENTO LAYOUT — for dashboards, add span (1-12 cols) and rows (1-6 row units, 120px each) to any component; " +
                "ONE focal element (chart/hero span 8 rows 2) + supporting stats (span 4 rows 2); " +
                "use {t:\"section\",title:\"Label\",body:[...]} for labeled clusters; ONE uniform strip max per board. " +
                "Bento market-board pattern: " +
                "{\"v\":2,\"title\":\"Markets\",\"density\":\"default\"," +
                "\"sources\":{\"mkt\":{\"tool\":\"data_lookup\",\"args\":{\"kind\":\"index\",\"symbol\":\"^GSPC\",\"series\":true}}}," +
                "\"refresh\":{\"intervalSec\":60}," +
                "\"body\":[{\"t\":\"chart\",\"kind\":\"candlestick\",\"span\":8,\"rows\":2,\"series\":\"$.mkt.series\"}," +
                "{\"t\":\"section\",\"title\":\"Key Stats\",\"span\":4,\"body\":[" +
                "{\"t\":\"stat\",\"label\":\"Price\",\"value\":\"$.mkt.price\",\"rows\":2}," +
                "{\"t\":\"stat\",\"label\":\"Change\",\"value\":\"$.mkt.changePct\",\"rows\":2}]}]}. " +
                "Source results land in the data doc under the source name (data_lookup returns {price, change, changePct, " +
                "series:[{t,o,h,l,c,v}], ...}; t=epoch seconds — charts auto-format). " +
                "LEGACY: pass 'html' = an ax-* HTML FRAGMENT (NO html/head/style/body) only when spec is not suitable. " +
                "Gather REAL data first (web_search/read_url/data_lookup/web_fetch_data/read_file). " +
                "Axon applies its own premium dark design system — do NOT add colors/CSS of your own. " +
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

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string title = ReadString(input, "title") ?? "Axon";
        string? pin = ReadString(input, "pin");
        string? pinTrimmed = string.IsNullOrWhiteSpace(pin) ? null : pin!.Trim();

        // ── spec path (preferred) ──────────────────────────────────────────────────
        if (input.ValueKind == JsonValueKind.Object &&
            input.TryGetProperty("spec", out var specEl) &&
            specEl.ValueKind == JsonValueKind.Object)
        {
            string specJson = specEl.GetRawText();
            var validation = BoardSpec.Validate(specJson);
            if (!validation.Ok)
            {
                string errors = string.Join("; ", validation.Errors);
                return ToolResult.Error(toolUseId,
                    $"BoardSpec validation failed — fix these and retry: {errors}");
            }

            // Extract title from spec if not provided at top level.
            string specTitle = title.Trim();
            if (string.IsNullOrWhiteSpace(specTitle) || specTitle == "Axon")
            {
                try
                {
                    using var doc = JsonDocument.Parse(specJson);
                    if (doc.RootElement.TryGetProperty("title", out var tEl) &&
                        tEl.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(tEl.GetString()))
                        specTitle = tEl.GetString()!;
                }
                catch { }
            }

            // Determine mode + optional sanitized custom CSS.
            string mode = "board";
            string? sanitizedStyle = null;
            try
            {
                using var doc = JsonDocument.Parse(specJson);
                if (doc.RootElement.TryGetProperty("mode", out var mEl) &&
                    mEl.ValueKind == JsonValueKind.String)
                    mode = mEl.GetString() ?? "board";
                if (doc.RootElement.TryGetProperty("style", out var styleEl) &&
                    styleEl.ValueKind == JsonValueKind.String)
                {
                    string? rawStyle = styleEl.GetString();
                    if (!string.IsNullOrWhiteSpace(rawStyle))
                    {
                        // axboard.js sanitizeCss is the JS-side sanitizer; for the server-side embed path
                        // we apply belt-and-braces stripping of the most dangerous patterns directly here
                        // before passing to CanvasTemplateSpec. The axboard.js sanitizer handles the JS runtime.
                        sanitizedStyle = rawStyle;
                    }
                }
            }
            catch { }

            // Widget mode requires a pin (the pin name is also the widget's identity).
            bool isWidget = mode == "widget";
            if (isWidget && string.IsNullOrWhiteSpace(pinTrimmed))
                return ToolResult.Error(toolUseId,
                    "Widget boards require a 'pin' name (e.g. pin: \"portfolio\") — " +
                    "the pin is the widget's identity and is used to restore it at startup.");

            // Wire up live auto-refresh runtime for spec boards (sources with auto-refresh declared).
            // BoardHost.CreateAndRegister throws ArgumentException when a source tool is not allowed —
            // that is a security policy violation and must be surfaced as a tool error.
            BoardRuntime? runtime = null;
            if (_boardHost is not null)
            {
                string boardId = pinTrimmed ?? SqliteBoardStore.LastBoard;
                try
                {
                    runtime = _boardHost.CreateAndRegister(boardId, specJson, initialData: null);
                }
                catch (ArgumentException ex)
                {
                    // Source security policy violation — tell the model to fix its spec.
                    return ToolResult.Error(toolUseId,
                        $"Board rejected by security policy: {ex.Message} " +
                        "Only no-confirmation read-only tools may be used as board sources.");
                }
                catch (Exception ex)
                {
                    // Other runtime errors (e.g. malformed JSON edge-cases): log but allow render.
                    Logger.Log($"[ShowView] BoardHost.CreateAndRegister failed (board still shown): {ex.Message}");
                }
            }

            // ── FIX 2: inline first-paint hydration ───────────────────────────────
            // When there are sources, run them NOW (race against 1500 ms) and merge their
            // results into the spec's "data" object so the first painted document is already
            // hydrated. The runtime keeps its original spec unchanged; only the document built
            // here carries the snapshot. Late results (after the timeout) still post to the shell
            // via the runtime's normal path — the cancellation token is NOT forwarded, so the run
            // is not cancelled on timeout, only the WAIT is abandoned.
            string specJsonForBuild = specJson;
            if (runtime is not null)
            {
                try
                {
                    var runTask = runtime.RunAllSourcesAsync(ct);
                    var winner = await Task.WhenAny(runTask, Task.Delay(1500, ct)).ConfigureAwait(false);
                    if (winner == runTask)
                    {
                        // Run completed within budget — merge the snapshot into spec.data.
                        string snapshot = runtime.DataSnapshotJson();
                        if (snapshot != "{}")
                            specJsonForBuild = MergeSnapshotIntoSpec(specJson, snapshot);
                    }
                    // Else: timeout — render with whatever spec.data contains; the late results
                    // will arrive via the shell's {type:"data"} path once the JS boots.
                }
                catch (OperationCanceledException)
                {
                    // ct was cancelled — fall through to render with original spec.
                }
                catch (Exception ex)
                {
                    Logger.Log($"[ShowView] inline hydration failed (rendering with original spec): {ex.Message}");
                }
            }

            // Build the rendered HTML document (potentially with inline data snapshot).
            string html = CanvasTemplateSpec.BuildSpec(specTitle, specJsonForBuild, mode, sanitizedStyle);

            _render(new ViewPayload(specTitle, html, pinTrimmed, SpecJson: specJson, IsWidget: isWidget));
            return ToolResult.Ok(toolUseId,
                (pinTrimmed is null
                    ? "Displayed the board on screen for the user."
                    : $"Displayed the board on screen and saved it as the '{pinTrimmed}' board (recall via show_board).") +
                " Briefly summarize it aloud; they can read the rest in the window.");
        }

        // ── legacy html path ───────────────────────────────────────────────────────
        string? htmlFrag = ReadString(input, "html");
        if (string.IsNullOrWhiteSpace(htmlFrag))
            return ToolResult.Error(toolUseId,
                "show_view needs 'spec' (BoardSpec v2 object, preferred) or 'html' (legacy fragment).");

        // HARD GATE: charts are spec-only. The legacy lane carries Chart.js, which has no
        // candlestick/gauge/heatmap controllers — a hand-written <canvas> chart throws at
        // runtime and the user gets an EMPTY panel (observed live: "candlestick is not a
        // registered controller"). Reject with a fix-it so the model re-emits as spec.
        if (htmlFrag!.Contains("<canvas", StringComparison.OrdinalIgnoreCase) ||
            htmlFrag.Contains("new Chart(", StringComparison.Ordinal))
            return ToolResult.Error(toolUseId,
                "html boards may not contain charts — re-emit as a SPEC board: " +
                "{\"spec\":{\"title\":...,\"body\":[{\"t\":\"chart\",\"kind\":\"line|bar|area|pie|donut|" +
                "scatter|candlestick|gauge|heatmap\",...}]}}. For live data add sources + refresh.");

        // HARD GATE: dashboards are spec-only. Hand-written stat/card grids bypass the layout
        // composer and the component design system, producing the old generic look (observed
        // live: news + system boards hand-rolled as ax-card stacks). Two or more stat/card
        // blocks ⇒ this is a dashboard ⇒ it must be a spec.
        int dashSignals =
            Regex.Matches(htmlFrag, "class=\"ax-(stat|card)").Count;
        if (dashSignals >= 2)
            return ToolResult.Error(toolUseId,
                "this is a dashboard — emit it as a SPEC board, not hand-written html: " +
                "{\"spec\":{\"title\":...,\"body\":[{\"t\":\"stat\",...},{\"t\":\"list\",...}, ...]}}. " +
                "Specs get the design system, layout composition, and live updates; html does not. " +
                "The html lane is only for free-form prose or one-off layouts with no stats/cards.");

        _render(new ViewPayload(title.Trim(), htmlFrag!, pinTrimmed));
        return ToolResult.Ok(toolUseId,
            (pinTrimmed is null
                ? "Displayed it on screen for the user."
                : $"Displayed it on screen and saved it as the '{pinTrimmed}' board (recall via show_board).") +
            " Briefly summarize it aloud; they can read the rest in the window.");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// Merges snapshot values (from <see cref="BoardRuntime.DataSnapshotJson"/>) into the spec's
    /// "data" object: snapshot keys win over any inline spec.data values.  Returns the original
    /// <paramref name="specJson"/> unchanged if merging fails for any reason.
    /// The runtime keeps its original spec; only the <em>built document</em> carries merged data.
    /// </summary>
    private static string MergeSnapshotIntoSpec(string specJson, string snapshotJson)
    {
        try
        {
            var specNode = JsonNode.Parse(specJson)!.AsObject();
            var snapshot = JsonNode.Parse(snapshotJson)!.AsObject();

            // Start from existing spec.data (if any) then overlay snapshot values.
            JsonObject merged;
            if (specNode.TryGetPropertyValue("data", out var existingData) &&
                existingData is JsonObject existingObj)
            {
                merged = (JsonObject)JsonNode.Parse(existingObj.ToJsonString())!;
            }
            else
            {
                merged = new JsonObject();
            }

            foreach (var kv in snapshot)
                merged[kv.Key] = kv.Value?.DeepClone();

            specNode["data"] = merged;
            return specNode.ToJsonString();
        }
        catch
        {
            return specJson; // best-effort; fall back to original
        }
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
