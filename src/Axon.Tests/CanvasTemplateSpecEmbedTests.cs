using System.Text.RegularExpressions;
using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Verifies that <see cref="CanvasTemplateSpec.BuildSpec"/> and
/// <see cref="CanvasTemplateSpec.ScriptSafe"/> never leave a literal
/// <c>&lt;/script</c> or <c>&lt;!--</c> sequence inside any embedded
/// &lt;script&gt; element — the two sequences that cause an HTML tokenizer
/// to terminate a script element early regardless of JS comment/string context.
///
/// <para>This is the automated gate for the class of bug where a spec data value
/// (or an inlined JS file) containing those sequences corrupts the rendered page.
/// Standalone <c>node --check</c> and Node unit tests cannot catch this because
/// they never test the file EMBEDDED in an HTML document.</para>
/// </summary>
public sealed class CanvasTemplateSpecEmbedTests
{
    // ── ScriptSafe helper unit tests ─────────────────────────────────────────

    [Theory]
    // Case-insensitive replace: found match is replaced with the lowercase form (<\/script).
    [InlineData("</script>", @"<\/script>")]
    [InlineData("</SCRIPT>", @"<\/script>")]
    [InlineData("</Script>", @"<\/script>")]
    [InlineData("</scripT", @"<\/script")]
    [InlineData("<!--", @"<\!--")]
    [InlineData("before</script>after", @"before<\/script>after")]
    [InlineData("a<!--b-->c", @"a<\!--b-->c")]
    [InlineData("safe string", "safe string")]
    [InlineData("", "")]
    public void ScriptSafe_ReplacesTerminators(string input, string expected)
    {
        Assert.Equal(expected, CanvasTemplateSpec.ScriptSafe(input));
    }

    [Fact]
    public void ScriptSafe_MultipleOccurrences_AllReplaced()
    {
        string input = "<!--a</script>b<!--c</SCRIPT>d";
        string result = CanvasTemplateSpec.ScriptSafe(input);
        Assert.DoesNotContain("<!--", result, StringComparison.Ordinal);
        Assert.DoesNotContain("</script", result, StringComparison.OrdinalIgnoreCase);
    }

    // ── HTML document structure helpers ──────────────────────────────────────

    /// <summary>
    /// Splits the document the way an HTML tokenizer ACTUALLY terminates a script element:
    /// at the FIRST case-insensitive "&lt;/script" (regardless of JS context).
    /// Returns the inner content of each &lt;script...&gt;...&lt;/script&gt; block.
    /// </summary>
    private static List<(string Attrs, string Content)> ExtractScriptBlocks(string html)
    {
        var result = new List<(string, string)>();
        // Find every opening <script> or <script ...> tag.
        var openRe = new Regex(@"<script(?:\s[^>]*)?>", RegexOptions.IgnoreCase);
        // Find the FIRST </script (case-insensitive) after each open tag.
        var closeRe = new Regex(@"</script", RegexOptions.IgnoreCase);

        int pos = 0;
        while (pos < html.Length)
        {
            var openMatch = openRe.Match(html, pos);
            if (!openMatch.Success) break;

            int contentStart = openMatch.Index + openMatch.Length;
            // Extract attrs from opening tag
            string attrs = openMatch.Value;

            // Find the FIRST </script after the open tag — this is where the HTML tokenizer ends.
            var closeMatch = closeRe.Match(html, contentStart);
            if (!closeMatch.Success) break;

            string content = html.Substring(contentStart, closeMatch.Index - contentStart);
            result.Add((attrs, content));

            // Advance past the close token to find the next block.
            pos = closeMatch.Index + closeMatch.Length;
        }
        return result;
    }

    // ── Core embedding invariants ─────────────────────────────────────────────

    private static readonly string SampleSpec = """
        {
          "v": 2,
          "title": "Embed Test",
          "mode": "board",
          "data": {
            "tricky": "value with </script> and <!-- comment --> inside",
            "normal": 42
          },
          "body": [
            { "t": "stat", "label": "Count", "value": "$.normal" },
            { "t": "text",  "content": "Hello </script> world" }
          ]
        }
        """;

    [Fact]
    public void BuildSpec_Board_NoScriptTerminatorInAnyScriptBlock()
    {
        string html = CanvasTemplateSpec.BuildSpec("Embed Test", SampleSpec, "board");
        var blocks = ExtractScriptBlocks(html);

        Assert.True(blocks.Count > 0, "at least one <script> block must be present");

        foreach (var (attrs, content) in blocks)
        {
            // An HTML tokenizer terminates the script at the FIRST </script —
            // none of the script blocks' inner content may contain it.
            Assert.DoesNotContain("</script", content, StringComparison.OrdinalIgnoreCase);
            // <!-- also terminates a script element via HTML comment rules.
            Assert.DoesNotContain("<!--", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BuildSpec_Board_ScriptBlockCount_MatchesTerminatorCount()
    {
        string html = CanvasTemplateSpec.BuildSpec("Embed Test", SampleSpec, "board");
        var blocks = ExtractScriptBlocks(html);

        // Every extracted script block was bounded by exactly one open + one </script terminator.
        // Re-count to confirm: the total number of literal </script in the FULL document must
        // equal the number of blocks we extracted (each extracted block consumes exactly one
        // terminator — if any block had a premature terminator, the extractor would produce more
        // blocks with shorter content than intended).
        int terminators = Regex.Matches(html, @"</script", RegexOptions.IgnoreCase).Count;

        // There must be at least one script block.
        Assert.True(blocks.Count > 0, "at least one script block expected");
        // The number of terminators must equal the number of blocks (no extra premature ones).
        Assert.Equal(blocks.Count, terminators);
    }

    [Fact]
    public void BuildSpec_Board_RendererArrivesIntact()
    {
        string html = CanvasTemplateSpec.BuildSpec("Embed Test", SampleSpec, "board");
        var blocks = ExtractScriptBlocks(html);

        // The assembled renderer block must export window.axBoard (the final export).
        // If axboard.js is bundled, the block containing it must be intact.
        bool hasRenderer = blocks.Any(b =>
            b.Content.Contains("window.axBoard", StringComparison.Ordinal) ||
            b.Content.Contains("axboard.js renderer not yet available", StringComparison.Ordinal) ||
            b.Content.Contains("axBoard.boot", StringComparison.Ordinal));

        Assert.True(hasRenderer, "renderer block (window.axBoard export or boot call) must be present and intact");
    }

    [Fact]
    public void BuildSpec_Board_SpecJsonEmbeddedWithEscape_RoundTripsValue()
    {
        // The spec data value contains "</script>" — in the embedded form this must
        // appear as "<\/script>" (ScriptSafe identity escape).  After the browser
        // JS-evaluates the JSON text, JSON.parse sees the original string again because
        // "\/" in JSON strings is identity (produces "/").
        string html = CanvasTemplateSpec.BuildSpec("Embed Test", SampleSpec, "board");

        // The raw embedded HTML must NOT contain the literal </script sequence
        // inside the ax-spec block.
        var blocks = ExtractScriptBlocks(html);
        var specBlock = blocks.FirstOrDefault(b =>
            b.Attrs.Contains("ax-spec", StringComparison.OrdinalIgnoreCase) ||
            b.Attrs.Contains("application/json", StringComparison.OrdinalIgnoreCase));

        // Locate the ax-spec block by searching for the id= in the content following the spec tag.
        // The ax-spec script uses type="application/json" and id="ax-spec".
        Assert.DoesNotContain("</script", html.Substring(
            html.IndexOf("ax-spec", StringComparison.OrdinalIgnoreCase),
            html.IndexOf("</script", html.IndexOf("ax-spec", StringComparison.OrdinalIgnoreCase),
                StringComparison.OrdinalIgnoreCase) -
            html.IndexOf("ax-spec", StringComparison.OrdinalIgnoreCase)),
            StringComparison.OrdinalIgnoreCase);

        // The escaped form must be present.
        Assert.Contains(@"<\/script", html, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSpec_App_NoScriptTerminatorInAnyScriptBlock()
    {
        // mode=app has a simpler structure (sandboxed iframe, no axboard.js),
        // but any dynamic spec data must still not corrupt the page if it
        // contained </script or <!-- sequences.
        string appSpec = """
            {
              "v": 2,
              "title": "App Test",
              "mode": "app",
              "appHtml": "<p>Hello</p>",
              "data": { "tricky": "value with </script> and <!-- here" }
            }
            """;
        string html = CanvasTemplateSpec.BuildSpec("App Test", appSpec, "app");
        var blocks = ExtractScriptBlocks(html);

        foreach (var (attrs, content) in blocks)
        {
            Assert.DoesNotContain("</script", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<!--", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BuildSpec_Widget_NoScriptTerminatorInAnyScriptBlock()
    {
        string widgetSpec = """
            {
              "v": 2,
              "title": "Widget",
              "mode": "widget",
              "data": { "x": "</script><!--" },
              "body": [{ "t": "stat", "label": "X", "value": "$.x" }]
            }
            """;
        string html = CanvasTemplateSpec.BuildSpec("Widget", widgetSpec, "widget");
        var blocks = ExtractScriptBlocks(html);

        foreach (var (attrs, content) in blocks)
        {
            Assert.DoesNotContain("</script", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<!--", content, StringComparison.Ordinal);
        }
    }

    // ── ECharts loading contract ──────────────────────────────────────────────

    [Fact]
    public void BuildSpec_Board_EChartsLoadedViaSrcTag_NotInlined()
    {
        // ECharts must arrive via a <script src="..."> tag (virtual host), NOT inlined.
        // Inlining 1.1MB of ECharts into every spec board document is the problem we fixed.
        string html = CanvasTemplateSpec.BuildSpec("Embed Test", SampleSpec, "board");

        // Must have a script src pointing to the virtual host.
        Assert.Contains("assets.axon.test/echarts.min.js", html, StringComparison.OrdinalIgnoreCase);

        // Must also have the CDN onerror fallback (for phone iframe / offline).
        Assert.Contains("cdn.jsdelivr.net", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("onerror", html, StringComparison.OrdinalIgnoreCase);

        // The inline chart library (chart.umd.min.js content) must NOT be inlined in spec boards.
        // A minimal fingerprint: Chart.js always contains "Chart.js" or "chartjs" in its banner.
        // We check that no script block has chart.umd inline content by verifying no block
        // contains the distinctive Chart.js IIFE wrapper that starts every build.
        Assert.DoesNotContain("\"chart.umd\"", html, StringComparison.OrdinalIgnoreCase);
        // Also: the ECharts script tag itself carries a src=, so echarts is NOT inlined.
        // Confirm: no src-less <script> block is suspiciously large AND contains ECharts-specific
        // bootstrap markers that only appear in the actual echarts.min.js bundle (not axboard.js).
        // The real echarts.min.js is ~1.1MB; axboard.js is ~70KB and contains 'echarts' only in comments.
        var blocks = ExtractScriptBlocks(html);
        bool echartsInlined = blocks.Any(b =>
            !b.Attrs.Contains("src=", StringComparison.OrdinalIgnoreCase) &&
            b.Content.Contains("echarts", StringComparison.OrdinalIgnoreCase) &&
            b.Content.Length > 500_000); // the real echarts.min.js is ~1.1MB; axboard.js is ~70KB
        Assert.False(echartsInlined, "ECharts must not be inlined as a src-less script block in spec board documents");
    }

    [Fact]
    public void BuildSpec_Board_EChartsBlock_HasCdnFallbackChain()
    {
        // The CDN fallback must load echarts from jsdelivr when the virtual host 404s.
        string html = CanvasTemplateSpec.BuildSpec("Embed Test", SampleSpec, "board");

        // The fallback script must reference jsdelivr echarts specifically.
        Assert.Contains("jsdelivr.net/npm/echarts", html, StringComparison.OrdinalIgnoreCase);

        // The onerror handler must be on the virtual-host script tag — it is the fallback trigger.
        int vhPos = html.IndexOf("assets.axon.test/echarts.min.js", StringComparison.OrdinalIgnoreCase);
        Assert.True(vhPos >= 0, "virtual host echarts src must be present");

        // Find the script tag that contains the virtual host URL.
        int tagStart = html.LastIndexOf('<', vhPos);
        int tagEnd = html.IndexOf('>', vhPos);
        Assert.True(tagEnd > tagStart, "echarts script tag must have a closing >");
        string scriptTag = html.Substring(tagStart, tagEnd - tagStart + 1);
        Assert.Contains("onerror", scriptTag, StringComparison.OrdinalIgnoreCase);
    }

    // ── Sanitized custom CSS embedding ───────────────────────────────────────

    [Fact]
    public void BuildSpec_Board_SanitizedStyle_EmbeddedAsStyleBlock()
    {
        // When a sanitized style is provided, it must appear as a <style> block,
        // and any literal </style in the sanitized output must be stripped (belt and braces).
        const string sanitizedCss = ".ax-shell .foo { color: red; }";
        string html = CanvasTemplateSpec.BuildSpec("Style Test", SampleSpec, "board", sanitizedCss);

        Assert.Contains("<style data-ax-custom=\"1\">", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".ax-shell .foo", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("color: red", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSpec_Board_SanitizedStyle_StyleTagInjectionNeutralized()
    {
        // Belt-and-braces: even if sanitizeCss somehow allowed a </style in the output,
        // BuildSpec must strip it so the custom <style> block cannot be closed prematurely.
        const string trickyStyle = ".ax-shell .foo { color: red; } </style><script>evil()</script>";
        string html = CanvasTemplateSpec.BuildSpec("Style Test", SampleSpec, "board", trickyStyle);

        // The literal </style string must not appear verbatim inside our custom style block.
        // After belt-and-braces replacement, it becomes <\/style.
        int customStart = html.IndexOf("<style data-ax-custom=\"1\">", StringComparison.OrdinalIgnoreCase);
        Assert.True(customStart >= 0, "custom style block must be present");
        int customEnd = html.IndexOf("</style>", customStart + 1, StringComparison.OrdinalIgnoreCase);
        Assert.True(customEnd > customStart, "custom style block must be closed");

        string customBlock = html.Substring(customStart, customEnd - customStart);
        // The literal </style must not appear inside the custom block (only <\/style is acceptable).
        Assert.DoesNotContain("</style", customBlock, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSpec_Board_NoSanitizedStyle_NoCustomStyleBlock()
    {
        // When no sanitized style is provided, the document must NOT contain a custom style block.
        string html = CanvasTemplateSpec.BuildSpec("No Style Test", SampleSpec, "board");
        Assert.DoesNotContain("data-ax-custom", html, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Regression pin for the four-round "empty chart in-app" bug: spec documents must navigate
/// AS-IS. Wrapping them in CanvasTemplate.Build ran ExtractBody, which discarded the head —
/// and with it the ECharts script tag — so window.echarts never existed inside the app and
/// every chart hydrated as an empty panel with zero errors (Brave smoke loads raw docs and
/// stayed green). These tests pin the navigation decision itself.
/// </summary>
public sealed class CanvasNavigationDocumentTests
{
    private const string Spec = """{"v":2,"title":"T","mode":"board","body":[{"t":"chart","kind":"line","labels":["a"],"series":[{"name":"s","data":[1]}]}]}""";

    private const string EChartsTag = "<script src=\"https://assets.axon.test/echarts.min.js\"";

    [Fact]
    public void SpecDocument_NavigatesUntouched_KeepingEChartsTag()
    {
        string doc = CanvasTemplateSpec.BuildSpec("T", Spec, "board");
        Assert.Contains(EChartsTag, doc, StringComparison.Ordinal);

        string nav = CanvasWindow.NavigationDocumentFor(doc, "T", isSpecDocument: true);
        Assert.Same(doc, nav); // identity — no wrapping, no head loss
        Assert.Contains(EChartsTag, nav, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyFragment_GetsTheDesignSystemWrap()
    {
        string nav = CanvasWindow.NavigationDocumentFor("<div class=\"ax-card\">hi</div>", "T", isSpecDocument: false);
        Assert.Contains("<!doctype html", nav, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ax-shell", nav, StringComparison.Ordinal);
    }

    [Fact]
    public void SpecDocument_WrappedInLegacyBuild_WouldLoseTheChartEngine_DocumentsTheBug()
    {
        // The exact failure shape this pin exists for: Build(ExtractBody) drops the head.
        string doc = CanvasTemplateSpec.BuildSpec("T", Spec, "board");
        string wrapped = CanvasTemplate.Build("T", doc);
        Assert.DoesNotContain(EChartsTag, wrapped, StringComparison.Ordinal);
    }

    // ── C1: theme class stamped into the generated HTML (travels to the phone) ───────

    [Fact]
    public void BoardMode_DefaultsToOpsThemeOnBody_WhenThemeAbsent()
    {
        string doc = CanvasTemplateSpec.BuildSpec(
            "T", """{"v":2,"title":"T","body":[{"t":"text","content":"x"}]}""", "board");
        // The class rides on the <body> element (not injected by CanvasWindow) so the phone,
        // which receives this document verbatim over the relay, themes identically.
        Assert.Contains("<body class=\"ax-theme-ops\">", doc, StringComparison.Ordinal);
    }

    [Fact]
    public void BoardMode_StampsHudTheme_WhenOptedIn()
    {
        string doc = CanvasTemplateSpec.BuildSpec(
            "T", """{"v":2,"title":"T","theme":"hud","body":[{"t":"text","content":"x"}]}""", "board");
        Assert.Contains("<body class=\"ax-theme-hud\">", doc, StringComparison.Ordinal);
        // The body carries hud, not ops (the ops CSS rules still live in the shared stylesheet).
        Assert.DoesNotContain("<body class=\"ax-theme-ops\"", doc, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyBuild_DefaultsToOpsTheme()
    {
        string doc = CanvasTemplate.Build("T", "<div class=\"ax-card\">hi</div>");
        Assert.Contains("<body class=\"ax-theme-ops\">", doc, StringComparison.Ordinal);
    }

    [Fact]
    public void ThemeClass_Helper_MapsOnlyExplicitHud()
    {
        CanvasTemplateSpec.DefaultThemeIsHud = false; // default preference
        Assert.Equal("ax-theme-ops", CanvasTemplateSpec.ThemeClass("""{"title":"T"}"""));
        Assert.Equal("ax-theme-ops", CanvasTemplateSpec.ThemeClass("""{"theme":"ops"}"""));
        Assert.Equal("ax-theme-hud", CanvasTemplateSpec.ThemeClass("""{"theme":"hud"}"""));
        Assert.Equal("ax-theme-ops", CanvasTemplateSpec.ThemeClass("""{"theme":"garbage"}"""));
        Assert.Equal("ax-theme-ops", CanvasTemplateSpec.ThemeClass("not json"));
    }

    [Fact]
    public void ThemeClass_UserHudPreference_AppliesToUnthemedBoards_ButExplicitThemeStillWins()
    {
        try
        {
            // The Settings "Cinematic HUD viewer theme" toggle: a board with no theme of its own follows the
            // user's global preference, while a board that pins its own theme is unaffected either way.
            CanvasTemplateSpec.DefaultThemeIsHud = true;
            Assert.Equal("ax-theme-hud", CanvasTemplateSpec.ThemeClass("""{"title":"T"}"""));   // unthemed → HUD
            Assert.Equal("ax-theme-ops", CanvasTemplateSpec.ThemeClass("""{"theme":"ops"}""")); // explicit ops still wins
            Assert.Equal("ax-theme-hud", CanvasTemplateSpec.ThemeClass("""{"theme":"hud"}"""));

            CanvasTemplateSpec.DefaultThemeIsHud = false;
            Assert.Equal("ax-theme-ops", CanvasTemplateSpec.ThemeClass("""{"title":"T"}"""));   // unthemed → ops
            Assert.Equal("ax-theme-hud", CanvasTemplateSpec.ThemeClass("""{"theme":"hud"}""")); // explicit hud still wins
        }
        finally { CanvasTemplateSpec.DefaultThemeIsHud = false; }
    }
}
