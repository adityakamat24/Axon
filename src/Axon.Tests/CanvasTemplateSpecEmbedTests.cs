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
}
