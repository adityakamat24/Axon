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
}
