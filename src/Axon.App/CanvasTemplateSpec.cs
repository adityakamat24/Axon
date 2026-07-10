using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Axon;

/// <summary>
/// Builds the full HTML document for a BoardSpec v2 board. The shell reuses
/// <see cref="CanvasTemplate"/>'s CSS and JS infrastructure; the spec and
/// renderer are injected into the page so the JS side (axboard.js) can boot and
/// hydrate components from the spec + data.
///
/// <para>For <c>mode=app</c>: emits the shell with a sandboxed iframe whose
/// <c>srcdoc</c> is the spec's <c>appHtml</c>, prepended with a strict CSP
/// meta tag. No script from appHtml can reach the host page.</para>
/// </summary>
internal static class CanvasTemplateSpec
{
    /// <summary>
    /// Makes a string safe to embed inside a &lt;script&gt; element by escaping the
    /// two sequences an HTML parser uses to terminate a script element early:
    /// <list type="bullet">
    ///   <item><c>&lt;/script</c> → <c>&lt;\/script</c> (semantically identical in JS: <c>\/</c> == <c>/</c>)</item>
    ///   <item><c>&lt;!--</c>    → <c>&lt;\!--</c>      (semantically identical in JS: <c>\!</c> == <c>!</c>)</item>
    /// </list>
    /// Both replacements are identity transforms for JavaScript/JSON content — they only matter
    /// to the HTML tokenizer, which never sees them inside an already-terminated script.
    /// </summary>
    internal static string ScriptSafe(string s) =>
        s.Replace("</script", @"<\/script", StringComparison.OrdinalIgnoreCase)
         .Replace("<!--", @"<\!--", StringComparison.Ordinal);

    /// <summary>
    /// Reads the optional <c>theme</c> field from a validated spec and maps it to the
    /// body class the design system keys its look off of. Default (absent/unrecognized)
    /// falls back to <see cref="DefaultBoardTheme"/> — the user's global preference. A board
    /// that declares its own <c>theme</c> ("ops"|"hud"|"terminal") always wins over that
    /// preference. Stamped into the generated HTML (not injected by the WebView host) so the
    /// phone iframe, which receives this same document verbatim through the relay, themes too.
    /// </summary>
    /// <summary>
    /// The user's global board-look preference (Settings → viewer theme), tri-state:
    /// <c>"ops"</c> | <c>"hud"</c> | <c>"terminal"</c> (product default). A board that explicitly
    /// declares its own <c>theme</c> still wins; this is only the fallback for boards that don't.
    /// Set once at startup and on Settings save (App.xaml.cs). A process-wide static because the render is a
    /// pure static builder and the look is one global preference, not per-board runtime state.
    /// </summary>
    internal static string DefaultBoardTheme = "terminal";

    /// <summary>
    /// Back-compat shim for the pre-tri-state hud/ops bool. Setting it still works exactly as before
    /// (false→"ops", true→"hud") so old call sites and tests keep compiling and behaving unchanged; prefer
    /// <see cref="DefaultBoardTheme"/> directly in new code. Reading collapses the tri-state preference to a
    /// bool (true only when it is exactly "hud").
    /// </summary>
    internal static bool DefaultThemeIsHud
    {
        get => string.Equals(DefaultBoardTheme, "hud", StringComparison.Ordinal);
        set => DefaultBoardTheme = value ? "hud" : "ops";
    }

    private static string NormalizeThemeClass(string? theme) => theme switch
    {
        "hud" => "ax-theme-hud",
        "ops" => "ax-theme-ops",
        "terminal" => "ax-theme-terminal",
        _ => "ax-theme-terminal",
    };

    internal static string ThemeClass(string specJson)
    {
        try
        {
            var root = JsonDocument.Parse(specJson).RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("theme", out var t) &&
                t.ValueKind == JsonValueKind.String)
            {
                // An explicit theme on the spec always wins (a board can pin its own look).
                string? declared = t.GetString();
                if (string.Equals(declared, "hud", StringComparison.Ordinal)) return "ax-theme-hud";
                if (string.Equals(declared, "ops", StringComparison.Ordinal)) return "ax-theme-ops";
                if (string.Equals(declared, "terminal", StringComparison.Ordinal)) return "ax-theme-terminal";
            }
        }
        catch { }
        // No explicit theme → the user's global preference.
        return NormalizeThemeClass(DefaultBoardTheme);
    }

    // Lazy-read axboard.js once from embedded resources; null if not yet bundled
    // (another agent writes it — see tasks/todo.md V1b).
    private static readonly Lazy<string?> AxBoardJs = new(() =>
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("Axon.Assets.axboard.js");
            if (stream is null) return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch { return null; }
    });

    // NOTE: Chart.js is NOT inlined for spec boards — ECharts is loaded via the virtual host
    // (https://assets.axon.test/echarts.min.js) with a jsdelivr CDN fallback. The massive
    // chart.umd.min.js inlining was removed for spec boards as a doc-size win.

    /// <summary>
    /// Builds a full HTML document for the given board.
    /// </summary>
    /// <param name="title">Board title (HTML-encoded automatically).</param>
    /// <param name="specJson">Validated spec JSON; embedded verbatim as <c>ax-spec</c>.</param>
    /// <param name="mode">"board", "app", or "widget".</param>
    /// <param name="sanitizedStyle">Optional sanitized per-board CSS (from spec.style, already sanitized).
    /// Embedded as a &lt;style&gt; block with any literal &lt;/style stripped.</param>
    public static string BuildSpec(string title, string specJson, string mode, string? sanitizedStyle = null)
    {
        string safeTitle = WebUtility.HtmlEncode(
            string.IsNullOrWhiteSpace(title) ? "Axon" : title.Trim());

        if (string.Equals(mode, "app", StringComparison.OrdinalIgnoreCase))
            return BuildAppMode(safeTitle, specJson);

        return BuildBoardMode(safeTitle, specJson, sanitizedStyle);
    }

    // ── board / widget mode ───────────────────────────────────────────────────────

    private static string BuildBoardMode(string safeTitle, string specJson, string? sanitizedStyle)
    {
        var sb = new StringBuilder();

        sb.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"color-scheme\" content=\"dark\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>").Append(safeTitle).Append("</title>");

        // ECharts: load from virtual host (fast, local, no network); CDN fallback for phone
        // iframe which cannot reach the virtual host. chart.umd.min.js is NOT inlined here
        // (massive doc-size win: spec boards no longer carry ~205KB of Chart.js per page).
        sb.Append(EChartsBlock());
        // hls.js for live HLS playback in the video/audio components (board mode only).
        sb.Append(HlsBlock());

        // CanvasTemplate CSS (internal accessor below).
        sb.Append("<style>").Append(CanvasTemplate.GetCss()).Append("</style>");

        // Per-board custom CSS (optional): already sanitized + scoped by axboard's sanitizeCss.
        // Belt-and-braces: strip any literal </style from the sanitized output before embedding.
        if (!string.IsNullOrEmpty(sanitizedStyle))
        {
            string safeCustomCss = sanitizedStyle.Replace("</style", @"<\/style",
                StringComparison.OrdinalIgnoreCase);
            sb.Append("<style data-ax-custom=\"1\">").Append(safeCustomCss).Append("</style>");
        }

        sb.Append("</head><body class=\"").Append(ThemeClass(specJson)).Append("\">");
        sb.Append("<div class=\"ax-shell\">");
        sb.Append("<header class=\"ax-header\"><div class=\"ax-title\">")
          .Append(safeTitle).Append("</div></header>");
        sb.Append("<main id=\"ax-board-root\" class=\"ax-content\"></main>");
        sb.Append("</div>");

        // CanvasTemplate JS (shared state/ask/tabs/morph/lightbox/selection).
        sb.Append("<script>").Append(ScriptSafe(CanvasTemplate.GetJs())).Append("</script>");

        // Spec payload — ScriptSafe so spec data values containing "</script" or "<!--"
        // cannot terminate the surrounding <script> element in the HTML tokenizer.
        sb.Append("<script id=\"ax-spec\" type=\"application/json\">");
        sb.Append(ScriptSafe(specJson));
        sb.Append("</script>");

        // Renderer — inline if bundled; placeholder comment otherwise.
        string? axboard = AxBoardJs.Value;
        if (axboard is not null)
        {
            sb.Append("<script>").Append(ScriptSafe(axboard)).Append("</script>");
        }
        else
        {
            sb.Append("<!-- axboard.js renderer not yet available -->");
            sb.Append("<script>document.getElementById('ax-board-root').innerHTML='<div class=\"ax-panel\">" +
                      "<p class=\"ax-snippet\" style=\"color:#FBBF24\">Board renderer (axboard.js) is not yet " +
                      "bundled in this build.</p></div>';</script>");
        }

        // NOTE: no explicit axBoard.boot() tag — axboard.js self-boots on load (and the ECharts/hls.js
        // CDN-fallback onload re-boots for late libs). A second boot tag caused a double render that
        // aborted the entrance transition (observed: "board ready → hydrating sources" twice per show).

        sb.Append("</body></html>");
        return sb.ToString();
    }

    // ── app mode ──────────────────────────────────────────────────────────────────

    private static string BuildAppMode(string safeTitle, string specJson)
    {
        // Extract appHtml from spec.
        string appHtml = "";
        try
        {
            var spec = JsonDocument.Parse(specJson).RootElement;
            if (spec.TryGetProperty("appHtml", out var ah) &&
                ah.ValueKind == JsonValueKind.String)
                appHtml = ah.GetString() ?? "";
        }
        catch { }

        // Prepend a strict CSP meta to the appHtml so scripts inside cannot reach out.
        const string cspMeta =
            "<meta http-equiv=\"Content-Security-Policy\" content=\"" +
            "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: https:;\">";

        string srcdocContent = cspMeta + appHtml;
        // srcdoc attribute value must escape &, ", <, > in the HTML attribute context.
        string srcdocAttr = WebUtility.HtmlEncode(srcdocContent);

        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"color-scheme\" content=\"dark\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>").Append(safeTitle).Append("</title>");
        sb.Append("<style>").Append(CanvasTemplate.GetCss()).Append("</style>");
        sb.Append("<style>body,html{margin:0;height:100%;overflow:hidden;}</style>");
        sb.Append("</head><body class=\"").Append(ThemeClass(specJson))
          .Append("\" style=\"margin:0;height:100%;\">");

        // Single sandboxed iframe — no same-origin, no parent access.
        sb.Append("<iframe sandbox=\"allow-scripts\" style=\"width:100%;height:100%;border:0\" srcdoc=\"");
        sb.Append(srcdocAttr);
        sb.Append("\"></iframe>");

        sb.Append("</body></html>");
        return sb.ToString();
    }

    // ── ECharts block ─────────────────────────────────────────────────────────────
    // Loads ECharts from the virtual host (AssetServer maps https://assets.axon.test/ to
    // the local versioned assets folder). A jsdelivr CDN onerror fallback ensures the
    // phone iframe (which cannot reach the virtual host) and offline-fallback cases still work.

    private static string EChartsBlock() =>
        // Primary: virtual host (fast, local, served by AssetServer).
        // Fallback: jsdelivr CDN via onerror — fires when file:// or phone iframe can't reach the
        // virtual host.  Once the CDN script loads we call axBoard.boot() again so chart divs that
        // were hydrated before echarts arrived get properly initialised.
        "<script src=\"https://assets.axon.test/echarts.min.js\" " +
        "onerror=\"var s=document.createElement('script');" +
        "s.src='https://cdn.jsdelivr.net/npm/echarts@6/dist/echarts.min.js';" +
        "s.onload=function(){if(window.axBoard&&window.axBoard.boot)window.axBoard.boot();};" +
        "document.head.appendChild(s);\"></script>";

    // ── hls.js block ──────────────────────────────────────────────────────────────
    // hls.js (light build) powers the `video`/`audio` components' live HLS (.m3u8) playback —
    // Chromium has no native HLS. Loaded SYNCHRONOUSLY in <head> (no async/defer) so `Hls` is
    // defined before axboard boots and hydrates media. Primary: virtual host (AssetServer);
    // jsdelivr CDN onerror fallback for the phone iframe, which cannot reach the virtual host.
    // Board mode only — app mode is a sandboxed CSP'd iframe and never gets the renderer/libs.
    private static string HlsBlock() =>
        "<script src=\"https://assets.axon.test/hls.min.js\" " +
        "onerror=\"var s=document.createElement('script');" +
        "s.src='https://cdn.jsdelivr.net/npm/hls.js@1/dist/hls.light.min.js';" +
        "document.head.appendChild(s);\"></script>";
}
