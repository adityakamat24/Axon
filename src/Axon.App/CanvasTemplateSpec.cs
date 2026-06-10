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

    // Same Chart.js local-file mechanism as CanvasTemplate.
    private static readonly Lazy<string> ChartJs = new(() =>
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "chart.umd.min.js");
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }
        catch { return ""; }
    });

    /// <summary>
    /// Builds a full HTML document for the given board.
    /// </summary>
    /// <param name="title">Board title (HTML-encoded automatically).</param>
    /// <param name="specJson">Validated spec JSON; embedded verbatim as <c>ax-spec</c>.</param>
    /// <param name="mode">"board", "app", or "widget".</param>
    public static string BuildSpec(string title, string specJson, string mode)
    {
        string safeTitle = WebUtility.HtmlEncode(
            string.IsNullOrWhiteSpace(title) ? "Axon" : title.Trim());

        if (string.Equals(mode, "app", StringComparison.OrdinalIgnoreCase))
            return BuildAppMode(safeTitle, specJson);

        return BuildBoardMode(safeTitle, specJson);
    }

    // ── board / widget mode ───────────────────────────────────────────────────────

    private static string BuildBoardMode(string safeTitle, string specJson)
    {
        var sb = new StringBuilder();

        sb.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"color-scheme\" content=\"dark\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>").Append(safeTitle).Append("</title>");

        // Chart.js — always included for spec boards (charts are first-class).
        sb.Append(ChartJsBlock());

        // CanvasTemplate CSS (internal accessor below).
        sb.Append("<style>").Append(CanvasTemplate.GetCss()).Append("</style>");

        sb.Append("</head><body>");
        sb.Append("<div class=\"ax-shell\">");
        sb.Append("<header class=\"ax-header\"><div class=\"ax-title\">")
          .Append(safeTitle).Append("</div></header>");
        sb.Append("<main id=\"ax-board-root\" class=\"ax-content\"></main>");
        sb.Append("</div>");

        // CanvasTemplate JS (shared state/ask/tabs/morph/lightbox/selection).
        // ScriptSafe: the shared JS is static app code (no dynamic values) but apply for
        // defence in depth — same policy as every other script embed.
        sb.Append("<script>").Append(ScriptSafe(CanvasTemplate.GetJs())).Append("</script>");

        // Spec payload — ScriptSafe so spec data values containing "</script" or "<!--"
        // cannot terminate the surrounding <script> element in the HTML tokenizer.
        sb.Append("<script id=\"ax-spec\" type=\"application/json\">");
        sb.Append(ScriptSafe(specJson));
        sb.Append("</script>");

        // Renderer — inline if bundled; placeholder comment otherwise.
        // ScriptSafe: axboard.js contains a comment with a regex literal that includes
        // the sequence </script, which terminates the element in the HTML tokenizer even
        // though it is inside a JS comment.
        string? axboard = AxBoardJs.Value;
        if (axboard is not null)
        {
            sb.Append("<script>").Append(ScriptSafe(axboard)).Append("</script>");
        }
        else
        {
            // axboard.js not yet bundled (V1b agent writes it).
            sb.Append("<!-- axboard.js renderer not yet available -->");
            sb.Append("<script>document.getElementById('ax-board-root').innerHTML='<div class=\"ax-panel\">" +
                      "<p class=\"ax-snippet\" style=\"color:#FBBF24\">Board renderer (axboard.js) is not yet " +
                      "bundled in this build. Waiting for V1b.</p></div>';</script>");
        }

        // Boot the renderer. (Static one-liner — no dynamic content, no ScriptSafe needed.)
        sb.Append("<script>if(typeof axBoard!=='undefined'&&axBoard.boot)axBoard.boot();</script>");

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
        sb.Append("</head><body style=\"margin:0;height:100%;\">");

        // Single sandboxed iframe — no same-origin, no parent access.
        sb.Append("<iframe sandbox=\"allow-scripts\" style=\"width:100%;height:100%;border:0\" srcdoc=\"");
        sb.Append(srcdocAttr);
        sb.Append("\"></iframe>");

        sb.Append("</body></html>");
        return sb.ToString();
    }

    // ── Chart.js block ────────────────────────────────────────────────────────────

    private static string ChartJsBlock()
    {
        string js = ChartJs.Value;
        return js.Length > 0
            ? "<script>" + js + "</script>"
            : "<script src=\"https://cdn.jsdelivr.net/npm/chart.js\"></script>";
    }
}
