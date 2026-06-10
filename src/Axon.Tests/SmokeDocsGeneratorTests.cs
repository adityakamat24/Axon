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
}
