using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Generates four smoke-test HTML documents by calling the REAL
/// <see cref="CanvasTemplateSpec.BuildSpec"/> and writing them to
/// relay/test/smoke-docs/ so the Node/Puppeteer harness (board-smoke.mjs) can
/// load them in a real Chromium and assert they actually render.
///
/// <para>GATE: only runs when AXON_SMOKE=1 is set, so CI never writes files by
/// accident.</para>
///
/// <para>Run with:</para>
/// <code>
///   $env:AXON_SMOKE='1'; dotnet test src/Axon.Tests/Axon.Tests.csproj -c Release --filter SmokeDocsGenerator
/// </code>
/// </summary>
[Collection("SmokeDocsGenerator")]
public sealed class SmokeDocsGeneratorTests
{
    // ── helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves the smoke-docs output directory relative to the solution root by
    /// walking up from the test assembly's location.
    /// </summary>
    private static string SmokeDocs()
    {
        // The test binary is at: src/Axon.Tests/bin/{Config}/{tfm}/
        // Walk up until we find the relay directory.
        string? dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir, "relay", "test", "smoke-docs");
            if (Directory.Exists(Path.Combine(dir, "relay")))
            {
                Directory.CreateDirectory(candidate);
                return candidate;
            }
            dir = Path.GetDirectoryName(dir);
        }
        throw new InvalidOperationException("Could not locate relay/test/smoke-docs from " +
            Assembly.GetExecutingAssembly().Location);
    }

    // ── spec factories ────────────────────────────────────────────────────────

    private static string KitchenSinkSpec() => """
        {
          "v": 2,
          "title": "Kitchen Sink Board",
          "mode": "board",
          "data": {
            "score": 9823,
            "pct": 78,
            "trend": "+12%",
            "status": "Healthy",
            "rows": [
              { "name": "Alpha",   "region": "US",  "revenue": 1420000, "growth": 0.23 },
              { "name": "Beta",    "region": "EU",  "revenue":  890000, "growth": -0.04 },
              { "name": "Gamma",   "region": "APAC","revenue": 2100000, "growth": 0.41 }
            ],
            "events": [
              { "date": "Jun 9",  "title": "Launch",        "body": "Product shipped to 1,200 users." },
              { "date": "Jun 8",  "title": "Beta gate",     "body": "All 161 Node assertions green." },
              { "date": "Jun 7",  "title": "MCP Apps live", "body": "CesiumJS globe + system monitor." }
            ]
          },
          "body": [
            {
              "t": "hero",
              "title": "Axon Board — Kitchen Sink",
              "value": "$.score",
              "sub": "All component types in one view",
              "tone": "positive"
            },
            {
              "t": "grid",
              "cols": 3,
              "items": [
                { "t": "stat", "label": "Score",   "value": "$.score",  "tone": "positive" },
                { "t": "stat", "label": "Percent", "value": "$.pct",    "unit": "%" },
                { "t": "stat", "label": "Trend",   "value": "$.trend",  "tone": "positive" }
              ]
            },
            {
              "t": "grid",
              "cols": 3,
              "items": [
                { "t": "badge", "text": "Status", "label": "$.status", "tone": "ok" },
                { "t": "badge", "text": "Warning", "label": "Degraded",  "tone": "warn" },
                { "t": "badge", "text": "Error",   "label": "Critical",  "tone": "err" }
              ]
            },
            {
              "t": "table",
              "cols": [
                { "label": "Name",    "key": "name" },
                { "label": "Region",  "key": "region" },
                { "label": "Revenue", "key": "revenue", "numeric": true },
                { "label": "Growth",  "key": "growth",  "numeric": true }
              ],
              "rows": "$.rows"
            },
            {
              "t": "progress",
              "label": "Deployment",
              "value": 78,
              "max": 100
            },
            {
              "t": "timeline",
              "items": "$.events"
            },
            {
              "t": "tabs",
              "items": [
                {
                  "id": "tab-summary",
                  "label": "Summary",
                  "children": [
                    { "t": "text", "content": "## Summary\n\nAll systems nominal. Score trending up." }
                  ]
                },
                {
                  "id": "tab-detail",
                  "label": "Detail",
                  "children": [
                    { "t": "kv", "items": [
                      { "key": "Version", "value": "2.0.0" },
                      { "key": "Build",   "value": "green" },
                      { "key": "Region",  "value": "us-east-1" }
                    ]}
                  ]
                }
              ]
            }
          ]
        }
        """;

    private static string ChartsSpec() => """
        {
          "v": 2,
          "title": "Charts Board",
          "mode": "board",
          "data": {},
          "body": [
            {
              "t": "grid",
              "cols": 2,
              "items": [
                {
                  "t": "chart",
                  "kind": "line",
                  "title": "Revenue Trend",
                  "labels": ["Jan","Feb","Mar","Apr","May","Jun"],
                  "series": [
                    { "name": "Product A", "data": [42, 58, 51, 73, 69, 88] },
                    { "name": "Product B", "data": [30, 35, 40, 44, 55, 62] }
                  ]
                },
                {
                  "t": "chart",
                  "kind": "area",
                  "title": "User Growth",
                  "labels": ["Jan","Feb","Mar","Apr","May","Jun"],
                  "series": [
                    { "name": "DAU", "data": [1200, 1800, 2400, 3100, 4200, 5800] }
                  ]
                },
                {
                  "t": "chart",
                  "kind": "candlestick",
                  "title": "OHLC Sample",
                  "series": [
                    { "t": "2026-06-01", "o": 100, "h": 115, "l": 98,  "c": 112 },
                    { "t": "2026-06-02", "o": 112, "h": 118, "l": 108, "c": 105 },
                    { "t": "2026-06-03", "o": 105, "h": 110, "l": 100, "c": 108 },
                    { "t": "2026-06-04", "o": 108, "h": 125, "l": 106, "c": 122 },
                    { "t": "2026-06-05", "o": 122, "h": 130, "l": 119, "c": 127 }
                  ]
                },
                {
                  "t": "chart",
                  "kind": "gauge",
                  "title": "CPU Usage",
                  "value": 62,
                  "min": 0,
                  "max": 100,
                  "label": "CPU %"
                }
              ]
            },
            {
              "t": "chart",
              "kind": "heatmap",
              "title": "Activity Heatmap",
              "xLabels": ["Mon","Tue","Wed","Thu","Fri","Sat","Sun"],
              "yLabels": ["00:00","06:00","12:00","18:00"],
              "cells": [
                [0,0,3],[1,0,7],[2,0,2],[3,0,9],[4,0,5],[5,0,1],[6,0,0],
                [0,1,12],[1,1,18],[2,1,15],[3,1,22],[4,1,17],[5,1,4],[6,1,2],
                [0,2,25],[1,2,31],[2,2,28],[3,2,35],[4,2,29],[5,2,8],[6,2,3],
                [0,3,19],[1,3,24],[2,3,21],[3,3,27],[4,3,23],[5,3,6],[6,3,1]
              ]
            }
          ]
        }
        """;

    /// <summary>
    /// The exact shape that failed live three times: a chart-kind alias component whose series is
    /// BOUND to a data_lookup-shaped result (camelCase, epoch-second points) instead of inline data,
    /// plus a stat bound into the same result and a line chart bound to the WHOLE result object
    /// (smart-unwrap path). The harness asserts the bindings resolve and ECharts gets real data.
    /// </summary>
    private static string BoundChartSpec() => """
        {
          "v": 2,
          "title": "Bound Live Chart",
          "mode": "board",
          "sources": {
            "spx": { "tool": "data_lookup", "args": { "kind": "index", "symbol": "^GSPC", "series": true } }
          },
          "refresh": { "intervalSec": 60 },
          "data": {
            "spx": {
              "kind": "index", "symbol": "^GSPC", "name": "S&P 500",
              "price": 7386.65, "change": -19.08, "changePct": -0.26,
              "currencyOrUnit": "USD", "updated": "2026-06-10T13:05:00Z",
              "series": [
                { "t": 1781096400, "o": 7390.1, "h": 7400.2, "l": 7380.0, "c": 7386.6, "v": 1200 },
                { "t": 1781100000, "o": 7386.6, "h": 7395.5, "l": 7370.2, "c": 7375.4, "v": 1900 },
                { "t": 1781103600, "o": 7375.4, "h": 7388.0, "l": 7361.9, "c": 7382.2, "v": 1500 },
                { "t": 1781107200, "o": 7382.2, "h": 7401.3, "l": 7380.8, "c": 7399.0, "v": 2100 },
                { "t": 1781110800, "o": 7399.0, "h": 7404.6, "l": 7385.1, "c": 7386.7, "v": 1700 }
              ]
            }
          },
          "body": [
            {
              "t": "row",
              "items": [
                { "t": "stat", "label": "S&P 500", "value": "$.spx.price", "detail": "USD" },
                { "t": "stat", "label": "Change",  "value": "$.spx.change" }
              ]
            },
            { "t": "candlestick", "title": "Intraday", "series": "$.spx.series" },
            { "t": "chart", "kind": "line", "title": "Close", "series": "$.spx" }
          ]
        }
        """;

    private static string WidgetSpec() => """
        {
          "v": 2,
          "title": "Compact Widget",
          "mode": "widget",
          "data": {
            "cpu": 41,
            "mem": 67,
            "disk": 52,
            "net": "12 Mb/s",
            "status": "nominal"
          },
          "body": [
            { "t": "stat", "label": "CPU",    "value": "$.cpu",    "unit": "%", "tone": "positive" },
            { "t": "stat", "label": "Memory", "value": "$.mem",    "unit": "%" },
            { "t": "stat", "label": "Disk",   "value": "$.disk",   "unit": "%" },
            { "t": "stat", "label": "Net",    "value": "$.net" },
            { "t": "badge","text": "$.status","tone": "ok" }
          ]
        }
        """;

    private static string CustomStyleSpec() => """
        {
          "v": 2,
          "title": "Custom Style Board",
          "mode": "board",
          "style": ".ax-shell .ax-card { border-top: 2px solid #7C5CFF; }",
          "data": {
            "greeting": "Hello from the custom-style board",
            "adversarial": "Safe value: <\/style><script>window.__XSS_EXECUTED=true;<\/script>"
          },
          "body": [
            {
              "t": "card",
              "headline": "Custom Styles Active",
              "snippet": "$.greeting"
            },
            {
              "t": "text",
              "content": "## Security Check\n\nData value rendered inert: **$.adversarial**"
            },
            {
              "t": "kv",
              "items": [
                { "key": "Adversarial value", "value": "$.adversarial" },
                { "key": "Status",            "value": "rendered inert" }
              ]
            }
          ]
        }
        """;

    // ── BoardSpec.Validate accepts a spec and returns it verbatim via result.Spec!
    // but we need to call CanvasTemplateSpec.BuildSpec which is internal.
    // We use a secondary reflection path that reaches it via the assembly's internal accessor.

    private static string BuildDirect(string title, string specJson, string mode,
                                      string? sanitizedStyle = null)
    {
        var result = BoardSpec.Validate(specJson);
        if (!result.Ok)
            throw new InvalidOperationException(
                $"Spec validation failed for '{title}': {string.Join("; ", result.Errors)}");

        return CanvasTemplateSpec.BuildSpec(title, result.Spec!, mode, sanitizedStyle);
    }

    // ── tests ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Generate_KitchenSink()
    {
        if (Environment.GetEnvironmentVariable("AXON_SMOKE") != "1") return;

        string spec = KitchenSinkSpec();
        string html = BuildDirect("Kitchen Sink Board", spec, "board");
        string path = Path.Combine(SmokeDocs(), "kitchen-sink.html");
        File.WriteAllText(path, html);

        Assert.True(File.Exists(path), $"expected file at {path}");
        Assert.True(new FileInfo(path).Length > 10_000, "kitchen-sink doc should be > 10KB");
    }

    [Fact]
    public void Generate_Charts()
    {
        if (Environment.GetEnvironmentVariable("AXON_SMOKE") != "1") return;

        string spec = ChartsSpec();
        string html = BuildDirect("Charts Board", spec, "board");
        string path = Path.Combine(SmokeDocs(), "charts.html");
        File.WriteAllText(path, html);

        Assert.True(File.Exists(path), $"expected file at {path}");
        Assert.True(new FileInfo(path).Length > 5_000, "charts doc should be > 5KB");
    }

    [Fact]
    public void Generate_BoundChart()
    {
        if (Environment.GetEnvironmentVariable("AXON_SMOKE") != "1") return;

        string spec = BoundChartSpec();
        string html = BuildDirect("Bound Live Chart", spec, "board");
        string path = Path.Combine(SmokeDocs(), "bound-chart.html");
        File.WriteAllText(path, html);

        Assert.True(File.Exists(path), $"expected file at {path}");
        Assert.True(new FileInfo(path).Length > 5_000, "bound-chart doc should be > 5KB");
    }

    [Fact]
    public void Generate_Widget()
    {
        if (Environment.GetEnvironmentVariable("AXON_SMOKE") != "1") return;

        string spec = WidgetSpec();
        string html = BuildDirect("Compact Widget", spec, "widget");
        string path = Path.Combine(SmokeDocs(), "widget.html");
        File.WriteAllText(path, html);

        Assert.True(File.Exists(path), $"expected file at {path}");
        Assert.True(new FileInfo(path).Length > 3_000, "widget doc should be > 3KB");
    }

    [Fact]
    public void Generate_CustomStyle()
    {
        if (Environment.GetEnvironmentVariable("AXON_SMOKE") != "1") return;

        // Extract the style from the spec for per-board CSS injection.
        // The spec.style value is already "sanitized" (the sanitizeCss call happens in BoardHost
        // at runtime; for the smoke test we pass it as-is since it's already valid CSS).
        const string sanitizedStyle = ".ax-shell .ax-card { border-top: 2px solid #7C5CFF; }";

        string spec = CustomStyleSpec();
        string html = BuildDirect("Custom Style Board", spec, "board", sanitizedStyle);
        string path = Path.Combine(SmokeDocs(), "custom-style.html");
        File.WriteAllText(path, html);

        Assert.True(File.Exists(path), $"expected file at {path}");

        // The custom style block must be present.
        Assert.Contains("<style data-ax-custom=\"1\">", html, StringComparison.OrdinalIgnoreCase);

        // The adversarial data value contains "</style><script>window.__XSS_EXECUTED=true;</script>".
        // ScriptSafe must have escaped </style and the embedded JSON blob must not contain a raw
        // </script> sequence that would terminate the ax-spec script element early.
        // The text "window.__XSS_EXECUTED=true;" can legitimately appear inside the JSON string
        // (as data), but the sequence "</script" must never appear raw inside any script block.
        // Verify: raw literal </script inside a raw (unescaped) position is absent.
        // The correct escaped form <\/script must be present instead.
        Assert.Contains(@"<\/script", html, StringComparison.Ordinal); // ScriptSafe ran
        // The Puppeteer harness asserts window.__XSS_EXECUTED stays undefined at runtime.
    }

    // ── BUG 1 smoke scenario: owner's real saved board uses row.body ──────────

    /// <summary>
    /// The owner's exact saved board (row+body, intervalSec 5).
    /// Validates BUG 1 fix: row.body children must pass BoardSpec.Validate and must
    /// produce ≥3 stat elements when rendered with realistic spx data.
    /// intervalSec 5 must validate (clamped at runtime per established contract).
    /// </summary>
    private static string OwnerReplaySpec() => """
        {"v":2,"title":"S&P 500 Live","mode":"board","sources":{"spx":{"tool":"data_lookup","args":{"kind":"index","symbol":"^GSPC","series":true}}},"refresh":{"intervalSec":5},"body":[{"t":"row","body":[{"t":"stat","label":"S&P 500","value":"$.spx.price","unit":"USD"},{"t":"stat","label":"Change","value":"$.spx.change"},{"t":"stat","label":"Change %","value":"$.spx.changePct","unit":"%"}]},{"t":"chart","kind":"candlestick","series":"$.spx.series","title":"Intraday"}]}
        """;

    /// <summary>
    /// The inline spec.data blob carried in the smoke HTML so the renderer gets the
    /// resolved numbers immediately (no live tool call in the smoke browser).
    /// </summary>
    private static string OwnerReplayData() =>
        """
        {"spx":{"kind":"index","symbol":"^GSPC","name":"S&P 500","price":7368.32,"change":-12.45,"changePct":-0.17,"currencyOrUnit":"USD","updated":"2026-06-10T14:00:00Z","series":[{"t":1749556200,"o":7370.0,"h":7380.5,"l":7360.2,"c":7368.3,"v":1100},{"t":1749559800,"o":7368.3,"h":7375.0,"l":7355.1,"c":7362.7,"v":1350},{"t":1749563400,"o":7362.7,"h":7371.8,"l":7358.0,"c":7370.4,"v":980},{"t":1749567000,"o":7370.4,"h":7385.2,"l":7367.3,"c":7381.1,"v":1620},{"t":1749570600,"o":7381.1,"h":7390.0,"l":7374.5,"c":7378.6,"v":1440},{"t":1749574200,"o":7378.6,"h":7386.0,"l":7370.0,"c":7372.1,"v":1200},{"t":1749577800,"o":7372.1,"h":7380.9,"l":7365.4,"c":7376.8,"v":1050},{"t":1749581400,"o":7376.8,"h":7388.3,"l":7373.2,"c":7385.5,"v":1380},{"t":1749585000,"o":7385.5,"h":7394.1,"l":7380.7,"c":7389.2,"v":1560},{"t":1749588600,"o":7389.2,"h":7398.6,"l":7383.0,"c":7394.8,"v":1720},{"t":1749592200,"o":7394.8,"h":7402.3,"l":7387.5,"c":7399.1,"v":1890},{"t":1749595800,"o":7399.1,"h":7408.7,"l":7393.4,"c":7404.6,"v":2010},{"t":1749599400,"o":7404.6,"h":7412.0,"l":7397.8,"c":7408.3,"v":1750},{"t":1749603000,"o":7408.3,"h":7416.5,"l":7402.1,"c":7413.9,"v":1640},{"t":1749606600,"o":7413.9,"h":7421.2,"l":7408.7,"c":7418.4,"v":1520},{"t":1749610200,"o":7418.4,"h":7426.0,"l":7412.3,"c":7422.7,"v":1430},{"t":1749613800,"o":7422.7,"h":7430.1,"l":7416.5,"c":7427.0,"v":1350},{"t":1749617400,"o":7427.0,"h":7435.5,"l":7420.8,"c":7431.2,"v":1280},{"t":1749621000,"o":7431.2,"h":7439.0,"l":7425.6,"c":7435.7,"v":1190},{"t":1749624600,"o":7435.7,"h":7442.4,"l":7429.3,"c":7439.1,"v":1100}]}}
        """;

    [Fact]
    public void Generate_OwnerReplay()
    {
        if (Environment.GetEnvironmentVariable("AXON_SMOKE") != "1") return;

        string spec = OwnerReplaySpec().Trim();

        // intervalSec: 5 must not be rejected by validation (clamped at runtime per contract).
        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok,
            "owner-replay spec must pass validation (intervalSec 5 is clamped, not rejected). Errors: " +
            string.Join("; ", result.Errors));

        // Inject inline data so the smoke browser gets resolved numbers without a live tool call.
        // We embed spec.data into the JSON blob by merging them at the JSON level.
        using var specDoc  = System.Text.Json.JsonDocument.Parse(spec);
        using var dataDoc  = System.Text.Json.JsonDocument.Parse(OwnerReplayData().Trim());
        var specObj = System.Text.Json.Nodes.JsonNode.Parse(spec)!.AsObject();
        specObj["data"] = System.Text.Json.Nodes.JsonNode.Parse(OwnerReplayData().Trim());
        string specWithData = specObj.ToJsonString();

        string html = CanvasTemplateSpec.BuildSpec("S&P 500 Live", specWithData, "board");
        string path = Path.Combine(SmokeDocs(), "owner-replay.html");
        File.WriteAllText(path, html);

        Assert.True(File.Exists(path), $"expected file at {path}");
        Assert.True(new FileInfo(path).Length > 5_000, "owner-replay doc should be > 5KB");

        // The spec JSON (escaped in the HTML) must contain the stat bindings.
        Assert.Contains("spx.price", html, StringComparison.Ordinal);
        Assert.Contains("spx.change", html, StringComparison.Ordinal);
    }

    // ── BUG 2 smoke scenario: respec-swap ─────────────────────────────────────

    /// <summary>
    /// A second spec for the respec-swap scenario — different title and chart data.
    /// </summary>
    private static string RespecSwapSpec() => """
        {"v":2,"title":"After Respec","mode":"board","data":{"vals":{"kind":"bar","series":[{"name":"Revenue","data":[42,58,73,69,88,95]}],"labels":["Jan","Feb","Mar","Apr","May","Jun"]}},"body":[{"t":"stat","label":"Status","value":"swapped"},{"t":"chart","kind":"line","title":"Trend After Swap","labels":["Jan","Feb","Mar","Apr","May","Jun"],"series":[{"name":"Revenue","data":[42,58,73,69,88,95]}]}]}
        """;

    [Fact]
    public void Generate_RespecSwap()
    {
        if (Environment.GetEnvironmentVariable("AXON_SMOKE") != "1") return;

        // Write the initial bound-chart doc (already generated by Generate_BoundChart).
        // The respec-swap smoke test REUSES the bound-chart.html file as the initial page,
        // then calls window.axBoard.respec() from the Puppeteer harness.
        // We just need to generate a "respec-target.json" sidecar that the harness reads
        // and passes to respec() both as an object AND as a string.

        string spec = RespecSwapSpec().Trim();
        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok,
            "respec-swap target spec must pass validation. Errors: " + string.Join("; ", result.Errors));

        // Write the sidecar JSON that the Puppeteer harness will read and pass to respec().
        string jsonPath = Path.Combine(SmokeDocs(), "respec-target.json");
        File.WriteAllText(jsonPath, spec);

        Assert.True(File.Exists(jsonPath), $"expected sidecar at {jsonPath}");
    }

    // ── Task 4: bento smoke scenario ──────────────────────────────────────────

    /// <summary>
    /// Market-pattern bento board: hero candlestick span 8 rows 2, four stats span 4 rows 2,
    /// section with a uniform strip row. Inline data so the smoke browser renders immediately.
    /// </summary>
    private static string BentoSpec() => """
        {
          "v": 2,
          "title": "Markets Bento",
          "mode": "board",
          "density": "default",
          "sources": {
            "mkt": { "tool": "data_lookup", "args": { "kind": "index", "symbol": "^GSPC", "series": true } }
          },
          "refresh": { "intervalSec": 60 },
          "data": {
            "mkt": {
              "kind": "index", "symbol": "^GSPC", "name": "S&P 500",
              "price": 7386.65, "change": -19.08, "changePct": -0.26,
              "high52": 7450.0, "low52": 6100.0,
              "currencyOrUnit": "USD", "updated": "2026-06-10T13:05:00Z",
              "series": [
                { "t": 1781096400, "o": 7390.1, "h": 7400.2, "l": 7380.0, "c": 7386.6, "v": 1200 },
                { "t": 1781100000, "o": 7386.6, "h": 7395.5, "l": 7370.2, "c": 7375.4, "v": 1900 },
                { "t": 1781103600, "o": 7375.4, "h": 7388.0, "l": 7361.9, "c": 7382.2, "v": 1500 },
                { "t": 1781107200, "o": 7382.2, "h": 7401.3, "l": 7380.8, "c": 7399.0, "v": 2100 },
                { "t": 1781110800, "o": 7399.0, "h": 7404.6, "l": 7385.1, "c": 7386.7, "v": 1700 }
              ]
            }
          },
          "body": [
            {
              "t": "chart",
              "kind": "candlestick",
              "title": "S&P 500 Intraday",
              "span": 8,
              "rows": 2,
              "series": "$.mkt.series"
            },
            { "t": "stat", "label": "Price",    "value": "$.mkt.price",     "span": 2 },
            { "t": "stat", "label": "Change",   "value": "$.mkt.change",    "span": 2 },
            { "t": "stat", "label": "Change %", "value": "$.mkt.changePct", "span": 2, "unit": "%" },
            { "t": "stat", "label": "52W High", "value": "$.mkt.high52",    "span": 2 },
            {
              "t": "section",
              "title": "Market Strip",
              "body": [
                { "t": "stat", "label": "S&P 500", "value": "$.mkt.price", "span": 3 },
                { "t": "stat", "label": "Change",  "value": "$.mkt.change", "span": 3 },
                { "t": "stat", "label": "Change %","value": "$.mkt.changePct", "span": 3, "unit": "%" },
                { "t": "stat", "label": "52W High","value": "$.mkt.high52",    "span": 3 }
              ]
            }
          ]
        }
        """;

    [Fact]
    public void Generate_Bento()
    {
        if (Environment.GetEnvironmentVariable("AXON_SMOKE") != "1") return;

        string spec = BentoSpec().Trim();

        // Bento spec must pass BoardSpec validation (section + span/rows).
        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok,
            "bento spec must pass validation. Errors: " + string.Join("; ", result.Errors));

        string html = BuildDirect("Markets Bento", spec, "board");
        string path = Path.Combine(SmokeDocs(), "bento.html");
        File.WriteAllText(path, html);

        Assert.True(File.Exists(path), $"expected file at {path}");
        Assert.True(new FileInfo(path).Length > 5_000, "bento doc should be > 5KB");

        // The bento CSS class must be present in the design system (board renders client-side).
        Assert.Contains("ax-bento", html, StringComparison.Ordinal);

        // The section CSS class must be present in the design system.
        Assert.Contains("ax-section-label", html, StringComparison.Ordinal);

        // Section title must be encoded in the embedded spec JSON.
        Assert.Contains("Market Strip", html, StringComparison.Ordinal);

        // spec JSON embedded in doc must contain span/rows fields (bento layout spec preserved).
        // The spec is pretty-printed so key-value pairs may have spaces after colons.
        Assert.True(
            html.Contains("\"span\":8", StringComparison.Ordinal) ||
            html.Contains("\"span\": 8", StringComparison.Ordinal),
            "spec JSON must contain span:8 (compact or pretty-printed)");
        Assert.True(
            html.Contains("\"rows\":2", StringComparison.Ordinal) ||
            html.Contains("\"rows\": 2", StringComparison.Ordinal),
            "spec JSON must contain rows:2 (compact or pretty-printed)");

        // The axboard.js renderer script must be embedded.
        Assert.Contains("buildBentoComponents", html, StringComparison.Ordinal);
    }

    // ── Task 3 smoke scenario: weather ────────────────────────────────────────

    /// <summary>
    /// Current-conditions weather board: temperature hero stat + feels-like/humidity/UV stats +
    /// hourly line chart with inline data + 5-day uniform forecast strip.
    /// Shape W layout should produce hero span-6 + secondaries + chart span-12 + strip section.
    /// </summary>
    private static string WeatherSpec() => """
        {
          "v": 2,
          "title": "Weather — New York",
          "mode": "board",
          "data": {},
          "body": [
            { "t": "stat", "label": "Temperature", "value": 22, "unit": "°C" },
            { "t": "stat", "label": "Feels Like",  "value": 20, "unit": "°C" },
            { "t": "stat", "label": "Humidity",    "value": 65, "unit": "%" },
            { "t": "stat", "label": "UV Index",    "value": 6,  "unit": "UV" },
            {
              "t": "chart",
              "kind": "line",
              "title": "Hourly Forecast",
              "labels": ["6am","9am","12pm","3pm","6pm","9pm"],
              "series": [
                { "name": "Temp °C", "data": [18, 21, 24, 26, 24, 19] }
              ]
            },
            { "t": "stat", "label": "Mon", "value": "24°" },
            { "t": "stat", "label": "Tue", "value": "22°" },
            { "t": "stat", "label": "Wed", "value": "19°" },
            { "t": "stat", "label": "Thu", "value": "21°" },
            { "t": "stat", "label": "Fri", "value": "25°" }
          ]
        }
        """;

    [Fact]
    public void Generate_Weather()
    {
        if (Environment.GetEnvironmentVariable("AXON_SMOKE") != "1") return;

        string spec = WeatherSpec().Trim();

        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok,
            "weather spec must pass validation. Errors: " + string.Join("; ", result.Errors));

        string html = BuildDirect("Weather — New York", spec, "board");
        string path = Path.Combine(SmokeDocs(), "weather.html");
        File.WriteAllText(path, html);

        Assert.True(File.Exists(path), $"expected file at {path}");
        Assert.True(new FileInfo(path).Length > 5_000, "weather doc should be > 5KB");

        // The renderer script must be embedded.
        Assert.Contains("buildBentoComponents", html, StringComparison.Ordinal);

        // Stat labels must appear in the embedded spec JSON.
        Assert.Contains("Temperature", html, StringComparison.Ordinal);
        Assert.Contains("Feels Like", html, StringComparison.Ordinal);
        Assert.Contains("Humidity", html, StringComparison.Ordinal);
        Assert.Contains("Hourly Forecast", html, StringComparison.Ordinal);
    }

    // ── Task 3 smoke scenario: agenda ─────────────────────────────────────────

    /// <summary>
    /// Agenda board: timeline with 5 entries including tones + kv rail with 3 pairs + ghost button.
    /// Shape TL layout: timeline span 8, kv + button span 4 rail.
    /// </summary>
    private static string AgendaSpec() => """
        {
          "v": 2,
          "title": "Sprint Agenda",
          "mode": "board",
          "data": {},
          "body": [
            {
              "t": "timeline",
              "items": [
                { "date": "Jun 10", "title": "Sprint review",    "body": "Shipped to 1,200 users.", "tone": "up" },
                { "date": "Jun 9",  "title": "Beta gate passed", "body": "All 717 Node tests green.", "tone": "up" },
                { "date": "Jun 8",  "title": "MCP host live",    "body": "Globe + system monitor.", "tone": "up" },
                { "date": "Jun 7",  "title": "Hotfix deployed",  "body": "Rollback resolved.",      "tone": "warn" },
                { "date": "Jun 6",  "title": "RFC approved",     "body": "Design spec signed off." }
              ]
            },
            {
              "t": "kv",
              "items": [
                { "key": "Sprint", "value": "3" },
                { "key": "Status", "value": "On Track" },
                { "key": "Owner",  "value": "Alpha Squad" }
              ]
            },
            { "t": "button", "label": "View Backlog", "variant": "ghost" }
          ]
        }
        """;

    [Fact]
    public void Generate_Agenda()
    {
        if (Environment.GetEnvironmentVariable("AXON_SMOKE") != "1") return;

        string spec = AgendaSpec().Trim();

        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok,
            "agenda spec must pass validation. Errors: " + string.Join("; ", result.Errors));

        string html = BuildDirect("Sprint Agenda", spec, "board");
        string path = Path.Combine(SmokeDocs(), "agenda.html");
        File.WriteAllText(path, html);

        Assert.True(File.Exists(path), $"expected file at {path}");
        Assert.True(new FileInfo(path).Length > 5_000, "agenda doc should be > 5KB");

        // The renderer script must be embedded.
        Assert.Contains("buildBentoComponents", html, StringComparison.Ordinal);

        // Timeline items must appear in the embedded spec JSON.
        Assert.Contains("Sprint review", html, StringComparison.Ordinal);
        Assert.Contains("Beta gate passed", html, StringComparison.Ordinal);

        // KV items must appear.
        Assert.Contains("Sprint", html, StringComparison.Ordinal);
        Assert.Contains("On Track", html, StringComparison.Ordinal);

        // Ghost button must appear.
        Assert.Contains("View Backlog", html, StringComparison.Ordinal);
    }

    // ── Task 3 smoke scenario: news ───────────────────────────────────────────

    /// <summary>
    /// News feed board: list with 6 items (some with sub + meta) + 2 badge rail.
    /// Shape LL layout: list span 8, badges span 4.
    /// Smoke check: list rows use ax-list-row, NOT ax-card boxes.
    /// </summary>
    private static string NewsSpec() => """
        {
          "v": 2,
          "title": "Tech News",
          "mode": "board",
          "data": {},
          "body": [
            {
              "t": "list",
              "items": [
                { "title": "Axon ships design-v3 polish",  "sub": "TechCrunch",  "meta": "1h ago" },
                { "title": "Markets tumble on rate fears",  "sub": "Reuters",     "meta": "2h ago" },
                { "title": "AI hits new reasoning benchmark", "sub": "Ars Technica", "meta": "3h ago" },
                { "title": "Severe weather alert issued",   "sub": "NWS",         "meta": "4h ago" },
                { "title": "Open-source model tops leaderboard",                   "meta": "5h ago" },
                { "title": "Local sports team wins playoffs", "sub": "ESPN",       "meta": "6h ago" }
              ]
            },
            { "t": "badge", "text": "Breaking", "tone": "warn" },
            { "t": "badge", "text": "Live",     "tone": "ok"   }
          ]
        }
        """;

    [Fact]
    public void Generate_News()
    {
        if (Environment.GetEnvironmentVariable("AXON_SMOKE") != "1") return;

        string spec = NewsSpec().Trim();

        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok,
            "news spec must pass validation. Errors: " + string.Join("; ", result.Errors));

        string html = BuildDirect("Tech News", spec, "board");
        string path = Path.Combine(SmokeDocs(), "news.html");
        File.WriteAllText(path, html);

        Assert.True(File.Exists(path), $"expected file at {path}");
        Assert.True(new FileInfo(path).Length > 5_000, "news doc should be > 5KB");

        // The renderer script must be embedded.
        Assert.Contains("buildBentoComponents", html, StringComparison.Ordinal);

        // List items must appear in the embedded spec JSON.
        Assert.Contains("Axon ships design-v3 polish", html, StringComparison.Ordinal);
        Assert.Contains("Markets tumble on rate fears", html, StringComparison.Ordinal);
        Assert.Contains("TechCrunch", html, StringComparison.Ordinal);

        // Badge rail must appear.
        Assert.Contains("Breaking", html, StringComparison.Ordinal);
        Assert.Contains("Live", html, StringComparison.Ordinal);
    }
}
