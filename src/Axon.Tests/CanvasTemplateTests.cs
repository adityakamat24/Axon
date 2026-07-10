using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="CanvasTemplate"/> — the pure shell that gives the canvas its PRODUCTION-CONSISTENT look by
/// wrapping the model's content fragment in the fixed Axon design system (so the model never writes CSS). Verifies
/// the design system is injected, the title is the (encoded) header, a bare fragment is preserved, and a model that
/// wrongly returns a FULL document gets its head/style discarded (only the body content is re-skinned).
/// </summary>
public sealed class CanvasTemplateTests
{
    [Fact]
    public void Build_InjectsDesignSystem_AndContent_AndTitle()
    {
        string html = CanvasTemplate.Build("Top News", "<div class=\"ax-grid\"><article class=\"ax-card\">hi</article></div>");

        Assert.Contains("<style>", html);
        Assert.Contains("--bg-base:#0B0B10", html);    // design-v3 tokens present
        Assert.Contains(".ax-card", html);
        Assert.Contains("ax-header", html);            // the chrome (title header) is provided by the shell
        Assert.Contains("Top News", html);             // the content title renders in the shell, not from the model
        // §12: the model's fragment is preserved but now HTML-encoded inside the sandboxed iframe's srcdoc
        // (no longer live in the top-level document).
        Assert.Contains(System.Net.WebUtility.HtmlEncode("<article class=\"ax-card\">hi</article>"), html);
        Assert.Contains("sandbox=\"allow-scripts\"", html); // the fragment rides a CSP-locked sandboxed frame
    }

    [Fact]
    public void Build_StripsFullDocument_KeepingOnlyBodyContent()
    {
        // A misbehaving model returns a whole document with its OWN <style>; we keep only the body and re-skin it,
        // so the look stays consistent (the model's competing CSS is dropped).
        string full = "<!doctype html><html><head><style>body{background:hotpink}</style></head>" +
                      "<body><div class=\"ax-card\">real content</div></body></html>";
        string html = CanvasTemplate.Build("X", full);

        Assert.DoesNotContain("hotpink", html);                       // the model's style was discarded
        // its body content survived — now HTML-encoded inside the sandboxed iframe srcdoc
        Assert.Contains(System.Net.WebUtility.HtmlEncode("<div class=\"ax-card\">real content</div>"), html);
        Assert.Contains("--bg-base:#0B0B10", html);                   // design-v3 design system applied
    }

    [Fact]
    public void Build_EncodesTitle_AndDefaultsWhenEmpty()
    {
        Assert.Contains("Tom &amp; Jerry", CanvasTemplate.Build("Tom & Jerry", "<p>x</p>"));
        Assert.Contains(">Axon<", CanvasTemplate.Build("   ", "<p>x</p>")); // blank title → brand default
    }

    [Fact]
    public void Build_IncludesEntranceChoreography_AndThumbStyle()
    {
        string html = CanvasTemplate.Build("X", "<p>x</p>");

        // The board "assembles" (staggered card entrance + title/accent-rule sweep) — the JARVIS feel.
        Assert.Contains("@keyframes ax-in", html);
        Assert.Contains("@keyframes ax-rule", html);
        Assert.Contains(".ax-card:nth-child(2){animation-delay:", html);
        // fill-mode must be BACKWARDS, not both/forwards — a forwards fill would pin transform:none and kill
        // the card hover lift after the entrance finishes.
        Assert.DoesNotContain("cubic-bezier(.2,.7,.3,1) both", html);
        // Accessibility: animations are dropped entirely under prefers-reduced-motion.
        Assert.Contains("prefers-reduced-motion", html);
        // The full-bleed card image class (real thumbnails, e.g. YouTube) ships in the design system.
        Assert.Contains(".ax-thumb", html);
    }

    [Fact]
    public void Build_IncludesClickToAskBridge_AndActionChipStyle()
    {
        string html = CanvasTemplate.Build("X", "<p>x</p>");

        // The delegated [data-ask] → postMessage bridge ships in every board (the canvas gates receipt).
        Assert.Contains("data-ask", html);
        Assert.Contains("chrome.webview.postMessage", html);
        Assert.Contains(".slice(0, 500)", html);   // board-side length cap matches CanvasGate.MaxAskLength
        Assert.Contains(".ax-action", html);       // the chip style ships in the design system
        Assert.Contains(".ax-stat", html);         // stat-card primitives (system dashboards) ship too
    }

    [Fact]
    public void Build_IncludesRichPrimitives_LightboxAndSelectionChip()
    {
        string html = CanvasTemplate.Build("X", "<p>x</p>");

        // The richer artifact vocabulary ships app-owned: gallery+lightbox, timeline, kanban, diff.
        Assert.Contains(".ax-gallery", html);
        Assert.Contains(".ax-lightbox", html);
        Assert.Contains(".ax-timeline", html);
        Assert.Contains(".ax-kanban", html);
        Assert.Contains(".ax-diff", html);
        // Lightbox JS targets gallery images (and ax-thumbs) and closes on Escape.
        Assert.Contains("ax-lightbox", html);
        Assert.Contains("Escape", html);
        // Selection-to-ask: the floating chip + the gated postMessage with the selection prefix.
        Assert.Contains(".ax-askchip", html);
        Assert.Contains("selected this text on the board", html);
        Assert.Contains(".slice(0, 380)", html);   // selection cap stays under CanvasGate.MaxAskLength
    }

    [Fact]
    public void Build_IncludesBoardPackV2Primitives_AndMorphMachinery()
    {
        string html = CanvasTemplate.Build("X", "<p>x</p>");

        // The expanded artifact vocabulary ships app-owned.
        foreach (string cls in new[] { ".ax-card.ax-lead", ".ax-fields", ".ax-rating", ".ax-steps",
                                       ".ax-spark", ".ax-cite", ".ax-sources", ".ax-article", ".ax-tabs" })
            Assert.Contains(cls, html);
        // Tabs switch app-side (zero LLM cost) and the chip click pulses.
        Assert.Contains("data-tab", html);
        Assert.Contains("ax-sent", html);
        // Morph-on-refresh: the page exposes axUpdate + the View Transition cross-fade timing.
        Assert.Contains("window.axUpdate", html);
        Assert.Contains("startViewTransition", html);
        Assert.Contains("::view-transition-old(root)", html);
        // Sparse-board + sticky-header polish.
        Assert.Contains(":has(> :first-child:last-child)", html);
        Assert.Contains("position:sticky", html);
    }

    [Fact]
    public void BuildShellInner_IsExactlyTheShellContentOfBuild()
    {
        // The morph path swaps the SANDBOXED shell inner into the live page — it must be byte-identical to
        // what a full Build puts inside .ax-shell (§12: Build now uses BuildShellInnerSandboxed so an in-place
        // morph carries the same CSP-locked iframe as a freshly navigated board).
        string inner = CanvasTemplate.BuildShellInnerSandboxed("Top News", "<div class=\"ax-grid\">x</div>");
        string full = CanvasTemplate.Build("Top News", "<div class=\"ax-grid\">x</div>");

        Assert.Contains("<div class=\"ax-shell\">" + inner + "</div>", full);
        Assert.StartsWith("<header class=\"ax-header\">", inner);
        Assert.Contains("Top News", inner);
        Assert.Contains("sandbox=\"allow-scripts\"", inner);
    }

    [Fact]
    public void Build_ShipsLivingCanvasKit_ControlsStateApiAndTitleNamespace()
    {
        string html = CanvasTemplate.Build("Tip Calculator", "<input class=\"ax-input\"><script>1</script>");

        // The interactive control kit is app-owned CSS.
        foreach (string cls in new[] { ".ax-input", ".ax-textarea", ".ax-select", ".ax-btn", ".ax-btn-ghost",
                                       ".ax-slider", ".ax-field-row", ".ax-result", ".ax-keypad" })
            Assert.Contains(cls, html);
        // The Axon.save/load state API ships in the bundle, namespaced by the page title — now inside the
        // sandboxed iframe's srcdoc (HTML-encoded), so it appears as encoded text in the full document.
        Assert.Contains("window.Axon", html);        // AxStateJs verbatim (encoding leaves identifiers intact)
        Assert.Contains("localStorage", html);
        // …so the head must carry the title for the namespace to be distinct per app.
        Assert.Contains("<title>Tip Calculator</title>", html);
        // A model-authored <script> survives — now HTML-encoded inside the sandboxed iframe (never live in
        // the top-level document, which is the whole point of the §12 CSP hardening).
        Assert.Contains(System.Net.WebUtility.HtmlEncode("<script>1</script>"), html);
        Assert.DoesNotContain("<script>1</script>", html); // NOT live in the top-level document
    }

    [Fact]
    public void Build_PreloadsChartJs_OnlyForCanvasFragments()
    {
        // A chart fragment gets Chart.js preloaded in the sandboxed iframe's <head> (§12: the fragment and its
        // preload now live inside the CSP-locked frame, before the iframe body, so `new Chart` still resolves).
        // The preload text survives HTML-encoding of the srcdoc (identifiers/URLs aren't affected by encoding).
        string chart = CanvasTemplate.Build("X", "<div class=\"ax-panel\"><canvas id=\"c\"></canvas></div>");
        bool preload = chart.IndexOf("Chart.js", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                       chart.Contains("chartjs", System.StringComparison.OrdinalIgnoreCase) ||
                       chart.Contains("cdn.jsdelivr.net/npm/chart.js", System.StringComparison.Ordinal);
        Assert.True(preload, "a canvas fragment must carry a Chart.js preload");

        // Non-chart fragments carry NO chart payload (no 200KB tax on every news board).
        string plain = CanvasTemplate.Build("X", "<p>hello</p>");
        Assert.DoesNotContain("cdn.jsdelivr.net/npm/chart.js", plain);
        Assert.True(plain.Length < chart.Length || !plain.Contains("Chart", System.StringComparison.Ordinal));
    }
}
