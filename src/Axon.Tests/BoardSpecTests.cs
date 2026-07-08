using System.Text;
using System.Text.Json;
using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="BoardSpec.Validate"/>: accept/reject cases, model-friendly error text,
/// source reference integrity, size limits, and app/widget mode constraints.
/// </summary>
public sealed class BoardSpecTests
{
    // ── Happy-path ────────────────────────────────────────────────────────────────

    [Fact]
    public void Valid_Minimal_Board()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "Test board",
              "body": [{"t":"text","md":"Hello"}]
            }
            """);
        Assert.True(result.Ok);
        Assert.Empty(result.Errors);
        Assert.NotNull(result.Spec);
    }

    [Fact]
    public void Valid_Full_Board_With_Sources_And_Refresh()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "Live board",
              "mode": "board",
              "sources": {
                "prices": { "tool": "get_prices", "args": {}, "bind": "priceData" }
              },
              "refresh": { "source": "prices", "intervalSec": 60 },
              "body": [
                { "t": "stat", "label": "BTC", "value": "$.priceData.btc" },
                { "t": "chart", "kind": "line", "labels": [], "series": [] }
              ]
            }
            """);
        Assert.True(result.Ok);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Valid_App_Mode()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "My App",
              "mode": "app",
              "appHtml": "<h1>Hello</h1>"
            }
            """);
        Assert.True(result.Ok);
    }

    [Fact]
    public void Valid_Widget_Mode()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "Widget",
              "mode": "widget",
              "body": [{"t":"badge","text":"OK"}]
            }
            """);
        Assert.True(result.Ok);
    }

    [Fact]
    public void Valid_Button_With_Tool_Action()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "Actions",
              "sources": {
                "refresh": { "tool": "fetch_data", "bind": "data" }
              },
              "body": [
                {
                  "t": "button",
                  "label": "Refresh",
                  "action": { "route": "tool", "source": "refresh" }
                }
              ]
            }
            """);
        Assert.True(result.Ok);
    }

    [Fact]
    public void Valid_Nested_Components()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "Nested",
              "body": [
                {
                  "t": "grid",
                  "items": [
                    { "t": "card", "title": "A", "body": [{"t":"badge","text":"x"}] },
                    { "t": "card", "title": "B" }
                  ]
                }
              ]
            }
            """);
        Assert.True(result.Ok);
    }

    [Fact]
    public void Valid_All_Action_Routes()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "Actions",
              "sources": { "s1": { "tool": "t1", "bind": "d1" } },
              "body": [
                { "t": "button", "label": "A", "action": { "route": "tool", "source": "s1" } },
                { "t": "button", "label": "B", "action": { "route": "message", "text": "hi" } },
                { "t": "button", "label": "C", "action": { "route": "context", "text": "ctx" } },
                { "t": "button", "label": "D", "action": { "route": "open", "url": "https://example.com" } }
              ]
            }
            """);
        Assert.True(result.Ok);
    }

    // ── Rejection cases ───────────────────────────────────────────────────────────

    [Fact]
    public void Rejects_Empty_Spec()
    {
        var result = BoardSpec.Validate("");
        Assert.False(result.Ok);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Rejects_Invalid_Json()
    {
        var result = BoardSpec.Validate("{not json}");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("not valid JSON"));
    }

    [Fact]
    public void Rejects_Wrong_Version()
    {
        var result = BoardSpec.Validate("""{ "v": 1, "title": "x" }""");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("v") && e.Contains("2"));
    }

    [Fact]
    public void Rejects_Missing_Title()
    {
        var result = BoardSpec.Validate("""{ "v": 2 }""");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("title"));
    }

    [Fact]
    public void Rejects_Empty_Title()
    {
        var result = BoardSpec.Validate("""{ "v": 2, "title": "  " }""");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("title"));
    }

    [Fact]
    public void Rejects_Invalid_Mode()
    {
        var result = BoardSpec.Validate("""{ "v": 2, "title": "x", "mode": "fullscreen" }""");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("mode") && e.Contains("fullscreen"));
    }

    [Fact]
    public void Rejects_App_Mode_Without_AppHtml()
    {
        var result = BoardSpec.Validate("""{ "v": 2, "title": "x", "mode": "app" }""");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("appHtml") && e.Contains("app"));
    }

    [Fact]
    public void Rejects_AppHtml_On_Non_App_Mode()
    {
        var result = BoardSpec.Validate("""{ "v": 2, "title": "x", "mode": "board", "appHtml": "<p>x</p>" }""");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("appHtml"));
    }

    [Fact]
    public void Rejects_Unknown_Source_In_Refresh()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "sources": { "a": { "tool": "t1", "bind": "d1" } },
              "refresh": { "source": "unknown_source", "intervalSec": 60 }
            }
            """);
        Assert.False(result.Ok);
        // Error must name the missing source — model-friendly.
        Assert.Contains(result.Errors, e => e.Contains("unknown_source") && e.Contains("sources"));
    }

    [Fact]
    public void Accepts_Interval_Below_60_Clamps_At_Runtime()
    {
        // F3: intervalSec < 60 is no longer rejected — BoardRuntime clamps it.
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "sources": { "a": { "tool": "t1", "bind": "d1" } },
              "refresh": { "source": "a", "intervalSec": 30 }
            }
            """);
        Assert.True(result.Ok);
    }

    [Fact]
    public void Rejects_NonInteger_IntervalSec()
    {
        // Non-integer type is still an error.
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "sources": { "a": { "tool": "t1", "bind": "d1" } },
              "refresh": { "source": "a", "intervalSec": "fast" }
            }
            """);
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("intervalSec"));
    }

    [Fact]
    public void Rejects_Too_Many_Sources()
    {
        var sources = string.Join(",", Enumerable.Range(1, 9)
            .Select(i => $"\"s{i}\": {{ \"tool\": \"t{i}\", \"bind\": \"d{i}\" }}"));
        var result = BoardSpec.Validate($"{{ \"v\": 2, \"title\": \"x\", \"sources\": {{ {sources} }} }}");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("8") || e.Contains("sources"));
    }

    [Fact]
    public void Rejects_Unknown_Source_In_Button_Action()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "sources": { "real": { "tool": "t1", "bind": "d" } },
              "body": [
                {
                  "t": "button",
                  "label": "Go",
                  "action": { "route": "tool", "source": "prices2" }
                }
              ]
            }
            """);
        Assert.False(result.Ok);
        // Error must identify the bad source name at the path — model-friendly.
        Assert.Contains(result.Errors, e => e.Contains("prices2") && e.Contains("sources"));
        Assert.Contains(result.Errors, e => e.Contains("body[0]"));
    }

    [Fact]
    public void Rejects_Open_Action_With_Non_Http_Url()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "body": [
                { "t": "button", "label": "Hack", "action": { "route": "open", "url": "javascript:alert(1)" } }
              ]
            }
            """);
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("http"));
    }

    [Fact]
    public void Rejects_Oversized_Spec()
    {
        // Build a spec > 200KB.
        string huge = new string('x', 210_000);
        var result = BoardSpec.Validate($"{{ \"v\": 2, \"title\": \"x\", \"data\": {{ \"big\": \"{huge}\" }} }}");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("200 KB"));
    }

    [Fact]
    public void Rejects_Too_Many_Components()
    {
        // 501 flat text components.
        var items = string.Join(",", Enumerable.Range(1, 501).Select(_ => "{\"t\":\"badge\",\"text\":\"x\"}"));
        var json = $"{{ \"v\": 2, \"title\": \"x\", \"body\": [{items}] }}";
        var result = BoardSpec.Validate(json);
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("500"));
    }

    // ── Error text quality ────────────────────────────────────────────────────────

    [Fact]
    public void Error_Paths_Are_Model_Friendly()
    {
        // A button at body[2] with a bad source: the error must contain "body[2].action.source"
        // and the bad source name so the LLM can pinpoint and fix it.
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "body": [
                {"t":"text","md":"a"},
                {"t":"text","md":"b"},
                {
                  "t": "button",
                  "label": "Go",
                  "action": { "route": "tool", "source": "prices2" }
                }
              ]
            }
            """);
        Assert.False(result.Ok);
        var err = result.Errors.FirstOrDefault(e => e.Contains("prices2"));
        Assert.NotNull(err);
        Assert.Contains("body[2]", err);
        Assert.Contains("prices2", err);
        Assert.Contains("sources", err);
    }

    // ── Tabs nesting ─────────────────────────────────────────────────────────────

    [Fact]
    public void Valid_Tabs_Nesting()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "Tabbed",
              "body": [
                {
                  "t": "tabs",
                  "tabs": [
                    { "label": "Tab 1", "body": [{"t":"text","md":"hello"}] },
                    { "label": "Tab 2", "body": [{"t":"badge","text":"x"}] }
                  ]
                }
              ]
            }
            """);
        Assert.True(result.Ok);
    }

    // ── Source tool/bind missing ──────────────────────────────────────────────────

    [Fact]
    public void Rejects_Source_Missing_Tool()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "sources": { "a": { "bind": "d1" } }
            }
            """);
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("sources.a.tool"));
    }

    [Fact]
    public void Accepts_Source_Missing_Bind_Defaults_To_Source_Name()
    {
        // F3: bind is now optional — defaults to source name at runtime.
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "sources": { "a": { "tool": "t1" } }
            }
            """);
        Assert.True(result.Ok);
    }

    [Fact]
    public void Rejects_Source_NonString_Bind()
    {
        // Non-string type for bind is still an error.
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "sources": { "a": { "tool": "t1", "bind": 42 } }
            }
            """);
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("sources.a.bind"));
    }

    [Fact]
    public void Accepts_Refresh_Without_Source_When_Sources_Declared()
    {
        // F3: refresh.source is optional when sources are declared — defaults to first.
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "sources": { "s1": { "tool": "t1", "bind": "d1" } },
              "refresh": { "intervalSec": 120 }
            }
            """);
        Assert.True(result.Ok);
    }

    [Fact]
    public void Accepts_Refresh_Without_IntervalSec()
    {
        // F3: intervalSec is optional — defaults to 300 at runtime.
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "sources": { "s1": { "tool": "t1", "bind": "d1" } },
              "refresh": { "source": "s1" }
            }
            """);
        Assert.True(result.Ok);
    }

    [Fact]
    public void Accepts_Refresh_All_True_WithNoSourceField_MultiSourceRefresh()
    {
        // WORKSTREAM C2d: a multi-source board (e.g. a portfolio) declares refresh.all=true instead of
        // refresh.source — BoardSpec's existing source-declared check only runs when "source" is PRESENT,
        // so omitting it (as PortfolioBoard does) already validates cleanly with zero changes to this file;
        // this test pins that behavior so it can't silently regress. BoardRuntime is what actually reruns
        // every declared source on each tick (see BoardRuntimeTests.RefreshAll_Tick_Reruns_EVERY_DeclaredSource).
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "Portfolio",
              "sources": {
                "sym0": { "tool": "data_lookup", "args": { "kind": "crypto", "symbol": "BTC" } },
                "sym1": { "tool": "data_lookup", "args": { "kind": "stock", "symbol": "SPY" } }
              },
              "refresh": { "all": true, "intervalSec": 60 },
              "body": [ { "t": "ticker", "items": [
                { "label": "BTC", "value": "$.sym0.price" }, { "label": "SPY", "value": "$.sym1.price" }
              ] } ]
            }
            """);
        Assert.True(result.Ok, string.Join("; ", result.Errors));
    }

    [Fact]
    public void Rejects_Refresh_Source_Explicitly_Naming_Unknown_Source()
    {
        // Explicit non-empty source that doesn't exist in sources is still rejected.
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "sources": { "a": { "tool": "t1", "bind": "d1" } },
              "refresh": { "source": "nonexistent", "intervalSec": 60 }
            }
            """);
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("nonexistent"));
    }

    // ── Component-type allowlist ──────────────────────────────────────────────────

    [Fact]
    public void Rejects_Unknown_Component_Type_With_Actionable_Message()
    {
        // Reproduction of the live failure pattern: a chart KIND (e.g. "candlestickChart")
        // used directly as t — now rejected with an actionable message. Note: the bare
        // alias "candlestick" IS accepted (it's in the allowlist), so we use a misspelled
        // variant to exercise the rejection path at body[2].
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "body": [
                {"t":"text","md":"intro"},
                {"t":"stat","label":"Price","value":"$100"},
                {"t":"candelstick","bind":"series"}
              ]
            }
            """);
        Assert.False(result.Ok);
        // Error must include path, the bad value, the valid-type list, and the chart hint.
        var err = result.Errors.FirstOrDefault(e => e.Contains("candelstick"));
        Assert.NotNull(err);
        Assert.Contains("body[2]", err);
        // Must contain the valid types guidance.
        Assert.Contains("grid", err);
        Assert.Contains("chart", err);
        // Must contain the chart-kind hint so model knows the fix.
        Assert.Contains("kind", err);
    }

    [Fact]
    public void Rejects_Unknown_Component_Type_Error_Contains_Valid_List_And_Chart_Hint()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "body": [{"t":"unknownxyz","label":"bad"}]
            }
            """);
        Assert.False(result.Ok);
        var err = result.Errors.FirstOrDefault(e => e.Contains("unknownxyz"));
        Assert.NotNull(err);
        // Valid type list present in error message.
        Assert.Contains("grid|card|stat|table|chart|hero|text|list|kv|badge|progress|timeline|tabs|image|gallery|video|embed|audio|input|button|row|html", err);
        // Chart kinds hint present.
        Assert.Contains("bar|line|area|pie|donut|scatter|candlestick|gauge|heatmap", err);
    }

    [Fact]
    public void Accepts_All_Valid_Component_Types()
    {
        // All legitimate types must be accepted without error.
        var validTypes = new[]
        {
            "grid", "card", "stat", "table", "chart", "hero", "text", "list",
            "kv", "badge", "progress", "timeline", "tabs", "image", "gallery",
            "input", "button", "row", "html",
        };

        foreach (var type in validTypes)
        {
            var json = $$"""
                {
                  "v": 2,
                  "title": "type test",
                  "body": [{"t":"{{type}}"}]
                }
                """;
            var result = BoardSpec.Validate(json);
            // None of the errors should be about an unknown component type.
            Assert.DoesNotContain(result.Errors,
                e => e.Contains($"\"{type}\"") && e.Contains("is not a component type"));
        }
    }

    [Fact]
    public void Accepts_Chart_Kind_Aliases_As_Component_Types()
    {
        // Chart-kind aliases are accepted as shorthand t values.
        var kinds = new[] { "bar", "line", "area", "pie", "donut", "scatter", "candlestick", "gauge", "heatmap" };

        foreach (var kind in kinds)
        {
            var json = $$"""
                {
                  "v": 2,
                  "title": "kind alias test",
                  "body": [{"t":"{{kind}}","series":[]}]
                }
                """;
            var result = BoardSpec.Validate(json);
            Assert.DoesNotContain(result.Errors,
                e => e.Contains($"\"{kind}\"") && e.Contains("is not a component type"));
        }
    }

    [Fact]
    public void Accepts_Chart_Kind_Alias_Candlestick()
    {
        // Specific regression: {"t":"candlestick","bind":"series"} must be accepted.
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "S&P 500",
              "sources": {"spx": {"tool": "data_lookup", "args": {"kind": "index", "symbol": "^GSPC", "series": true}}},
              "refresh": {"intervalSec": 60},
              "body": [{"t":"candlestick","series":"$.spx.series"}]
            }
            """);
        Assert.DoesNotContain(result.Errors,
            e => e.Contains("candlestick") && e.Contains("is not a component type"));
    }

    [Fact]
    public void Rejects_Unknown_Type_In_Nested_Grid_Items_With_Correct_Path()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "body": [
                {
                  "t": "grid",
                  "items": [
                    {"t": "stat", "label": "OK"},
                    {"t": "linechart", "series": []}
                  ]
                }
              ]
            }
            """);
        Assert.False(result.Ok);
        var err = result.Errors.FirstOrDefault(e => e.Contains("linechart"));
        Assert.NotNull(err);
        // Path must reflect the nested location.
        Assert.Contains("body[0].items[1]", err);
        Assert.Contains("is not a component type", err);
    }

    [Fact]
    public void Rejects_Unknown_Type_In_Nested_Tabs_Body_With_Correct_Path()
    {
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "body": [
                {
                  "t": "tabs",
                  "tabs": [
                    {
                      "label": "Tab 1",
                      "body": [
                        {"t": "text", "md": "ok"},
                        {"t": "piechart", "series": []}
                      ]
                    }
                  ]
                }
              ]
            }
            """);
        Assert.False(result.Ok);
        var err = result.Errors.FirstOrDefault(e => e.Contains("piechart"));
        Assert.NotNull(err);
        // Path must include the tab nesting.
        Assert.Contains("body[0].tabs[0].body[1]", err);
        Assert.Contains("is not a component type", err);
    }

    [Fact]
    public void Component_Type_Check_Is_Case_Insensitive()
    {
        // "Chart" and "GRID" should be accepted, not rejected.
        var result = BoardSpec.Validate("""
            {
              "v": 2,
              "title": "x",
              "body": [
                {"t":"Chart","kind":"bar","series":[]},
                {"t":"GRID","items":[{"t":"badge","text":"x"}]}
              ]
            }
            """);
        Assert.DoesNotContain(result.Errors,
            e => e.Contains("is not a component type"));
    }

    // ── BUG 1: container child-key strictness ─────────────────────────────────

    [Theory]
    [InlineData("items")]
    [InlineData("body")]
    [InlineData("children")]
    public void Row_ValidatesChildren_WithAnyChildKey(string childKey)
    {
        // BoardSpec.Validate must accept row with any of items|body|children.
        string spec = $$"""
            {
              "v": 2,
              "title": "Row test",
              "body": [{
                "t": "row",
                "{{childKey}}": [
                  {"t":"stat","label":"A","value":"1"},
                  {"t":"stat","label":"B","value":"2"}
                ]
              }]
            }
            """;
        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok,
            $"row with child key '{childKey}' must pass validation. Errors: {string.Join("; ", result.Errors)}");
    }

    [Theory]
    [InlineData("items")]
    [InlineData("body")]
    [InlineData("children")]
    public void Grid_ValidatesChildren_WithAnyChildKey(string childKey)
    {
        string spec = $$"""
            {
              "v": 2,
              "title": "Grid test",
              "body": [{
                "t": "grid",
                "cols": 2,
                "{{childKey}}": [
                  {"t":"badge","label":"X"},
                  {"t":"badge","label":"Y"}
                ]
              }]
            }
            """;
        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok,
            $"grid with child key '{childKey}' must pass validation. Errors: {string.Join("; ", result.Errors)}");
    }

    [Theory]
    [InlineData("items")]
    [InlineData("body")]
    [InlineData("children")]
    public void Card_ValidatesChildren_WithAnyChildKey(string childKey)
    {
        string spec = $$"""
            {
              "v": 2,
              "title": "Card test",
              "body": [{
                "t": "card",
                "headline": "My Card",
                "{{childKey}}": [
                  {"t":"badge","label":"Status"}
                ]
              }]
            }
            """;
        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok,
            $"card with child key '{childKey}' must pass validation. Errors: {string.Join("; ", result.Errors)}");
    }

    [Theory]
    [InlineData("items")]
    [InlineData("body")]
    [InlineData("children")]
    public void Tab_ValidatesPerTabChildren_WithAnyChildKey(string childKey)
    {
        // Each tab entry may use items|body|children for its content.
        string spec = $$"""
            {
              "v": 2,
              "title": "Tabs test",
              "body": [{
                "t": "tabs",
                "tabs": [{
                  "id": "t1",
                  "label": "Tab 1",
                  "{{childKey}}": [{"t":"badge","label":"Hi"}]
                }]
              }]
            }
            """;
        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok,
            $"tab with per-tab child key '{childKey}' must pass validation. Errors: {string.Join("; ", result.Errors)}");
    }

    [Fact]
    public void OwnerReplay_RowBody_ValidatesAndCountsChildren()
    {
        // The owner's exact production spec: row+body with 3 stats.
        // intervalSec 5 must be accepted (clamped at runtime, not rejected).
        const string spec = """{"v":2,"title":"S&P 500 Live","mode":"board","sources":{"spx":{"tool":"data_lookup","args":{"kind":"index","symbol":"^GSPC","series":true}}},"refresh":{"intervalSec":5},"body":[{"t":"row","body":[{"t":"stat","label":"S&P 500","value":"$.spx.price","unit":"USD"},{"t":"stat","label":"Change","value":"$.spx.change"},{"t":"stat","label":"Change %","value":"$.spx.changePct","unit":"%"}]},{"t":"chart","kind":"candlestick","series":"$.spx.series","title":"Intraday"}]}""";
        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok,
            "owner-replay spec must pass validation. Errors: " + string.Join("; ", result.Errors));
    }
}

/// <summary>
/// Model-variance gate: catches the "$PRICE"-style invented placeholder grammar and
/// sources-with-zero-bindings boards observed live (the model occasionally emits these;
/// both rendered as dead boards with zero errors before this gate).
/// </summary>
public sealed class BoardSpecBindingSanityTests
{
    [Xunit.Fact]
    public void SourcesWithNoBindings_Rejected_WithFixIt()
    {
        var r = BoardSpec.Validate("""
            {"v":2,"title":"T","sources":{"spx":{"tool":"data_lookup","args":{}}},
             "body":[{"t":"stat","label":"Price","value":"7300"}]}
            """);
        Xunit.Assert.False(r.Ok);
        Xunit.Assert.Contains(r.Errors, e => e.Contains("no component binds"));
    }

    [Xunit.Fact]
    public void DollarUppercasePlaceholder_Rejected_WithGrammarHint()
    {
        var r = BoardSpec.Validate("""
            {"v":2,"title":"T","sources":{"spx":{"tool":"data_lookup","args":{}}},
             "body":[{"t":"stat","label":"Price","value":"$PRICE"},
                     {"t":"stat","label":"Chg","value":"$.spx.change"}]}
            """);
        Xunit.Assert.False(r.Ok);
        Xunit.Assert.Contains(r.Errors, e => e.Contains("$PRICE") && e.Contains("$.spx.price"));
    }

    [Xunit.Fact]
    public void ProperBindings_StillValidate()
    {
        var r = BoardSpec.Validate("""
            {"v":2,"title":"T","sources":{"spx":{"tool":"data_lookup","args":{}}},
             "body":[{"t":"stat","label":"Price","value":"$.spx.price"}]}
            """);
        Xunit.Assert.True(r.Ok, string.Join("; ", r.Errors));
    }

    [Xunit.Fact]
    public void LiteralDollarAmounts_NotMistakenForPlaceholders()
    {
        // "$1,234" and "$99 OFF" must not trip the uppercase-placeholder rule.
        var r = BoardSpec.Validate("""
            {"v":2,"title":"T",
             "body":[{"t":"stat","label":"Deal","value":"$99"},
                     {"t":"stat","label":"Cap","value":"$1,234"}]}
            """);
        Xunit.Assert.True(r.Ok, string.Join("; ", r.Errors));
    }

    [Xunit.Fact]
    public void NoSources_PlainBoard_Unaffected()
    {
        var r = BoardSpec.Validate("""
            {"v":2,"title":"T","body":[{"t":"text","content":"hello"}]}
            """);
        Xunit.Assert.True(r.Ok, string.Join("; ", r.Errors));
    }

    // ── C1: theme field (ops|hud) ──────────────────────────────────────────────────

    [Fact]
    public void Theme_Absent_Is_Valid_DefaultsToOps()
    {
        // No theme field → valid (the shell defaults the look to "ops").
        var r = BoardSpec.Validate("""{"v":2,"title":"T","body":[{"t":"text","content":"x"}]}""");
        Assert.True(r.Ok, string.Join("; ", r.Errors));
    }

    [Theory]
    [InlineData("ops")]
    [InlineData("hud")]
    public void Theme_KnownValues_AreValid(string theme)
    {
        var r = BoardSpec.Validate(
            $$"""{"v":2,"title":"T","theme":"{{theme}}","body":[{"t":"text","content":"x"}]}""");
        Assert.True(r.Ok, string.Join("; ", r.Errors));
    }

    [Fact]
    public void Theme_UnknownValue_IsRejected_LikeOtherEnums()
    {
        var r = BoardSpec.Validate(
            """{"v":2,"title":"T","theme":"neon","body":[{"t":"text","content":"x"}]}""");
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains("theme") && e.Contains("neon"));
    }

    [Fact]
    public void Theme_NonString_IsRejected()
    {
        var r = BoardSpec.Validate(
            """{"v":2,"title":"T","theme":5,"body":[{"t":"text","content":"x"}]}""");
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains("theme"));
    }

    // ── C1: checklist is an allowed component type ─────────────────────────────────

    [Fact]
    public void Checklist_IsAllowedComponentType()
    {
        var r = BoardSpec.Validate("""
            {"v":2,"title":"Tasks","body":[
              {"t":"checklist","items":[{"id":"a","label":"Do the thing","checked":false}]}]}
            """);
        Assert.True(r.Ok, string.Join("; ", r.Errors));
    }
}
