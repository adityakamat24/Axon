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
                "timeline, tabs, image, gallery, video, embed, audio, input, button, row, html, section. " +
                "MEDIA: {t:\"video\",src:\"https://….m3u8|.mp4\"} plays a live HLS stream or a clip (muted-autoplay); " +
                "{t:\"embed\",provider:\"youtube\",id:\"VIDEO_ID\"} embeds a YouTube video; {t:\"audio\",src:\"https://…\"} " +
                "plays radio/podcast. Media srcs must be https (or a $.source binding). For NEWS prefer the show_news tool. " +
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
            // Shared spec-render path (also used by show_news). Renders + wires live refresh.
            return await RenderSpecAsync(toolUseId, specEl.GetRawText(), title, pinTrimmed, _render, _boardHost, ct)
                .ConfigureAwait(false);
        }

        // ── legacy html path ───────────────────────────────────────────────────────
        string? htmlFrag = ReadString(input, "html");
        if (string.IsNullOrWhiteSpace(htmlFrag))
            return ToolResult.Error(toolUseId,
                "show_view needs 'spec' (BoardSpec v2 object, preferred) or 'html' (legacy fragment).");

        // HARD GATE: Chart.js charts are spec-only (the legacy Chart.js lacks candlestick/gauge/heatmap
        // controllers → an empty panel). BUT a bare <canvas> driven by the model's own <script> is a GAME
        // or a custom visualization (snake, a particle field, a clock) — a legitimate interactive raw-HTML
        // app. Bouncing those into the spec pipeline rendered them INVISIBLE (observed live: "I don't see
        // anything in the game"). So gate ONLY on actual Chart.js usage, never on a bare <canvas>.
        if (htmlFrag!.Contains("new Chart(", StringComparison.Ordinal))
            return ToolResult.Error(toolUseId,
                "Chart.js charts are spec-only — re-emit as a SPEC board: " +
                "{\"spec\":{\"title\":...,\"body\":[{\"t\":\"chart\",\"kind\":\"line|bar|area|pie|donut|" +
                "scatter|candlestick|gauge|heatmap\",...}]}}. (A bare <canvas> game or custom visualization is fine here.)");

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

    /// <summary>
    /// Renders a BoardSpec v2 board end-to-end: derive/validate the title, create the live-refresh
    /// runtime for declared sources, race first-paint hydration (1500 ms) and merge the snapshot,
    /// build the document, and display it via <paramref name="render"/>. Shared by <c>show_view</c>
    /// (model-authored spec) and <c>show_news</c> (server-built spec). Static so callers only need
    /// the render callback + optional <see cref="BoardHost"/>.
    /// </summary>
    internal static async Task<ToolResult> RenderSpecAsync(
        string toolUseId, string specJson, string? titleArg, string? pinTrimmed,
        Action<ViewPayload?> render, BoardHost? boardHost, CancellationToken ct,
        int firstPaintBudgetMs = 1500)
    {
        string title = string.IsNullOrWhiteSpace(titleArg) ? "Axon" : titleArg!;

        // Inject a title if the model omitted one, so a merely-missing title can't block a valid board.
        specJson = EnsureSpecTitle(specJson, title);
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
                if (!string.IsNullOrWhiteSpace(rawStyle)) sanitizedStyle = rawStyle;
            }
        }
        catch { }

        // Widget mode requires a pin (the pin name is also the widget's identity).
        bool isWidget = mode == "widget";
        if (isWidget && string.IsNullOrWhiteSpace(pinTrimmed))
            return ToolResult.Error(toolUseId,
                "Widget boards require a 'pin' name (e.g. pin: \"portfolio\") — " +
                "the pin is the widget's identity and is used to restore it at startup.");

        // Wire up live auto-refresh runtime (sources). CreateAndRegister throws ArgumentException when
        // a source tool is not allowed — a security policy violation surfaced as a tool error.
        BoardRuntime? runtime = null;
        if (boardHost is not null)
        {
            string boardId = pinTrimmed ?? SqliteBoardStore.LastBoard;
            try
            {
                runtime = boardHost.CreateAndRegister(boardId, specJson, initialData: null);
            }
            catch (ArgumentException ex)
            {
                return ToolResult.Error(toolUseId,
                    $"Board rejected by security policy: {ex.Message} " +
                    "Only no-confirmation read-only tools may be used as board sources.");
            }
            catch (Exception ex)
            {
                Logger.Log($"[ShowView] BoardHost.CreateAndRegister failed (board still shown): {ex.Message}");
            }
        }

        // Inline first-paint hydration: run sources NOW (race the first-paint budget) and merge WHATEVER
        // completed into spec.data so the first painted document is already hydrated. The data snapshot
        // reflects each source the moment it finishes (RunSourceAsync writes _data under lock per-source),
        // so we merge regardless of which task won the race — a single slow straggler (e.g. calendar at
        // 1.69 s) no longer discards the fast sources that already landed (the proven blank-briefing bug).
        // Sources still running keep going; their late results arrive via the shell's {type:"data"} path.
        // ct cancels the WAIT only, not the run.
        string specJsonForBuild = specJson;
        if (runtime is not null)
        {
            try
            {
                // First-paint variant (not the plain RunAllSourcesAsync): also claims the OnShellReady
                // suppression flags so the {type:"ready"} frame the shell posts ~1.3s later does not
                // re-run every source a second time (the double-hydration bug — see BoardRuntime.cs).
                var runTask = runtime.RunAllSourcesForFirstPaintAsync(ct);
                await Task.WhenAny(runTask, Task.Delay(firstPaintBudgetMs, ct)).ConfigureAwait(false);
                string snapshot = runtime.DataSnapshotJson();
                if (snapshot != "{}")
                    specJsonForBuild = MergeSnapshotIntoSpec(specJson, snapshot);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Log($"[ShowView] inline hydration failed (rendering with original spec): {ex.Message}");
            }
        }

        string html = CanvasTemplateSpec.BuildSpec(specTitle, specJsonForBuild, mode, sanitizedStyle);
        render(new ViewPayload(specTitle, html, pinTrimmed, SpecJson: specJson, IsWidget: isWidget));
        return ToolResult.Ok(toolUseId,
            (pinTrimmed is null
                ? "Displayed the board on screen for the user."
                : $"Displayed the board on screen and saved it as the '{pinTrimmed}' board (recall via show_board).") +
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

    /// <summary>
    /// Guarantees the spec carries a non-empty top-level <c>title</c> so a model that omitted one isn't sent
    /// into a validation-retry loop (which burns the round budget and can end the turn in silence). Prefers
    /// the caller's top-level <paramref name="topLevelTitleArg"/>, then the first section's title, then a
    /// generic default. Returns the JSON unchanged (best-effort) on any parse problem.
    /// </summary>
    private static string EnsureSpecTitle(string specJson, string? topLevelTitleArg)
    {
        try
        {
            if (JsonNode.Parse(specJson) is not JsonObject obj) return specJson;
            if (!string.IsNullOrWhiteSpace(JStr(obj["title"]))) return specJson;

            string? argTitle = !string.IsNullOrWhiteSpace(topLevelTitleArg) && topLevelTitleArg!.Trim() != "Axon"
                ? topLevelTitleArg!.Trim() : null;
            obj["title"] = argTitle ?? FirstSectionTitle(obj) ?? "Axon";
            return obj.ToJsonString();
        }
        catch { return specJson; }
    }

    /// <summary>The title of the first <c>section</c> component in the spec body, if any — a sensible fallback
    /// heading for a board whose author labelled its sections but forgot the top-level title.</summary>
    private static string? FirstSectionTitle(JsonObject spec)
    {
        try
        {
            if (spec["body"] is JsonArray body)
                foreach (var item in body)
                    if (item is JsonObject c && JStr(c["t"]) == "section" &&
                        JStr(c["title"]) is { } st && !string.IsNullOrWhiteSpace(st))
                        return st.Trim();
        }
        catch { }
        return null;
    }

    /// <summary>Reads a JSON string value, or null when the node is absent or not a string.</summary>
    private static string? JStr(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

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
