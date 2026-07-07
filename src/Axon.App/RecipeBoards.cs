using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;

namespace Axon;

/// <summary>
/// Server-side builders + thin tools for the high-frequency "show me X" boards — a guaranteed gorgeous,
/// live, HUD-framed layout for markets and weather, mirroring <see cref="NewsBoard"/> + <see cref="ShowNewsTool"/>.
/// Each emits a BoardSpec v2 bound to the keyless $0 <c>data_lookup</c> source and renders through the shared
/// <see cref="ShowViewTool.RenderSpecAsync"/> path (validation + live refresh + first-paint hydration).
/// </summary>
internal static class MarketBoard
{
    /// <summary>Builds the live market BoardSpec: a scrolling ticker + a candlestick chart + a key-stats rail.</summary>
    public static string Build(string kind, string symbol)
    {
        string k = NormalizeKind(kind);
        string sym = string.IsNullOrWhiteSpace(symbol) ? "AAPL" : symbol.Trim();

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = sym + " — Live",
            ["mode"] = "board",
            ["sources"] = new JsonObject
            {
                ["mkt"] = new JsonObject
                {
                    ["tool"] = "data_lookup",
                    ["args"] = new JsonObject { ["kind"] = k, ["symbol"] = sym, ["series"] = true },
                },
            },
            ["refresh"] = new JsonObject { ["source"] = "mkt", ["intervalSec"] = 60 },
            ["data"] = new JsonObject { ["mkt"] = new JsonObject { ["series"] = new JsonArray() } },
            ["body"] = new JsonArray
            {
                // Ticker label is the LITERAL symbol (known now); value/delta bind live so they tween on refresh.
                new JsonObject { ["t"] = "ticker", ["span"] = 12, ["items"] = new JsonArray {
                    new JsonObject { ["label"] = sym, ["value"] = "$.mkt.price", ["delta"] = "$.mkt.changePct" } } },
                new JsonObject { ["t"] = "chart", ["kind"] = "candlestick", ["span"] = 8, ["rows"] = 3,
                    ["label"] = "Intraday", ["series"] = "$.mkt.series" },
                new JsonObject { ["t"] = "section", ["title"] = "Key stats", ["span"] = 4, ["rows"] = 3, ["body"] = new JsonArray {
                    new JsonObject { ["t"] = "stat", ["label"] = "Price", ["value"] = "$.mkt.price", ["unit"] = "$.mkt.currencyOrUnit", ["rows"] = 2 },
                    new JsonObject { ["t"] = "stat", ["label"] = "Change",   ["value"] = "$.mkt.change" },
                    new JsonObject { ["t"] = "stat", ["label"] = "Change %", ["value"] = "$.mkt.changePct" },
                } },
            },
        };
        return spec.ToJsonString();
    }

    private static string NormalizeKind(string? kind)
    {
        string k = (kind ?? "").Trim().ToLowerInvariant();
        return k is "index" or "crypto" or "fx" or "stock" ? k : "stock";
    }
}

/// <summary>Server-side builder for the live weather board: current temp + conditions + an hourly chart.</summary>
internal static class WeatherBoard
{
    public static string Build(string city)
    {
        string c = string.IsNullOrWhiteSpace(city) ? "London" : city.Trim();
        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = "Weather — " + Cap(c),
            ["mode"] = "board",
            ["sources"] = new JsonObject
            {
                ["wx"] = new JsonObject
                {
                    ["tool"] = "data_lookup",
                    ["args"] = new JsonObject { ["kind"] = "weather", ["symbol"] = c, ["series"] = true },
                },
            },
            ["refresh"] = new JsonObject { ["source"] = "wx", ["intervalSec"] = 600 },
            ["data"] = new JsonObject { ["wx"] = new JsonObject { ["series"] = new JsonArray(), ["daily"] = new JsonArray() } },
            ["body"] = new JsonArray
            {
                new JsonObject { ["t"] = "stat", ["label"] = "Temperature", ["value"] = "$.wx.price", ["unit"] = "°C", ["span"] = 6, ["rows"] = 2 },
                new JsonObject { ["t"] = "stat", ["label"] = "Conditions",  ["value"] = "$.wx.name", ["span"] = 6, ["rows"] = 2 },
                new JsonObject { ["t"] = "chart", ["kind"] = "area", ["label"] = "Hourly temperature",
                    ["span"] = 12, ["rows"] = 2, ["series"] = "$.wx.series", ["scale"] = true },
                new JsonObject { ["t"] = "section", ["title"] = "7-day forecast", ["span"] = 12, ["body"] = new JsonArray {
                    new JsonObject { ["t"] = "table", ["rows"] = "$.wx.daily", ["cols"] = new JsonArray {
                        new JsonObject { ["key"] = "date", ["label"] = "Day" },
                        new JsonObject { ["key"] = "max", ["label"] = "High °C", ["numeric"] = true },
                        new JsonObject { ["key"] = "min", ["label"] = "Low °C", ["numeric"] = true },
                        new JsonObject { ["key"] = "cond", ["label"] = "Conditions" } } } } },
            },
        };
        return spec.ToJsonString();
    }

    private static string Cap(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];
}

/// <summary>Server-side builder for the live "how's my PC" board: memory gauge + battery + disks + top processes.</summary>
internal static class SystemBoard
{
    public static string Build()
    {
        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = "System — this PC",
            ["mode"] = "board",
            ["sources"] = new JsonObject
            {
                ["sys"] = new JsonObject { ["tool"] = "get_system_stats", ["args"] = new JsonObject() },
                ["procs"] = new JsonObject { ["tool"] = "list_processes", ["args"] = new JsonObject { ["sortBy"] = "memory", ["limit"] = 8 } },
            },
            ["refresh"] = new JsonObject { ["source"] = "sys", ["intervalSec"] = 60 },
            ["data"] = new JsonObject { ["sys"] = new JsonObject { ["drives"] = new JsonArray() }, ["procs"] = new JsonArray() },
            ["body"] = new JsonArray
            {
                new JsonObject { ["t"] = "chart", ["kind"] = "gauge", ["label"] = "Memory used", ["span"] = 4, ["rows"] = 2,
                    ["value"] = "$.sys.memoryUsedPercent", ["min"] = 0, ["max"] = 100 },
                new JsonObject { ["t"] = "stat", ["label"] = "Battery",  ["value"] = "$.sys.batteryPercent", ["unit"] = "%", ["span"] = 4, ["rows"] = 2 },
                new JsonObject { ["t"] = "stat", ["label"] = "C: free",  ["value"] = "$.sys.drives[0].freeGB", ["unit"] = "GB", ["span"] = 4, ["rows"] = 2 },
                new JsonObject { ["t"] = "section", ["title"] = "Disks", ["span"] = 12, ["body"] = new JsonArray {
                    new JsonObject { ["t"] = "table", ["rows"] = "$.sys.drives", ["cols"] = new JsonArray {
                        new JsonObject { ["key"] = "name", ["label"] = "Drive" },
                        new JsonObject { ["key"] = "freeGB", ["label"] = "Free GB", ["numeric"] = true },
                        new JsonObject { ["key"] = "totalGB", ["label"] = "Total GB", ["numeric"] = true } } } } },
                new JsonObject { ["t"] = "section", ["title"] = "Top memory", ["span"] = 12, ["body"] = new JsonArray {
                    new JsonObject { ["t"] = "table", ["rows"] = "$.procs", ["cols"] = new JsonArray {
                        new JsonObject { ["key"] = "name", ["label"] = "Process" },
                        new JsonObject { ["key"] = "workingSetMB", ["label"] = "RAM (MB)", ["numeric"] = true },
                        new JsonObject { ["key"] = "pid", ["label"] = "PID", ["numeric"] = true } } } } },
            },
        };
        return spec.ToJsonString();
    }
}

/// <summary>The <c>show_market</c> tool — one-call live market board (ticker + candlestick + stats). $0, keyless.</summary>
public sealed class ShowMarketTool : ITool
{
    public const string ToolName = "show_market";
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    public ShowMarketTool(Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        _render = render;
        _boardHost = boardHost;
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show a LIVE market board: a candlestick chart + a scrolling ticker + key stats (price, change, " +
                "change %) for a stock/index/crypto/fx, auto-refreshing every 60 s. Use for \"what's AAPL doing\", " +
                "\"how's bitcoin\", \"S&P today\", \"track NVDA\". Args: 'symbol' (e.g. AAPL, MSFT, bitcoin, ^GSPC, " +
                "EURUSD), 'kind' (stock|index|crypto|fx — default stock; use index for ^GSPC/SPX/NDX, crypto for " +
                "bitcoin/ethereum, fx for EURUSD). $0, keyless. Prefer this over show_view for a single ticker.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "symbol": { "type": "string", "description": "Ticker / coin / index / fx pair (e.g. AAPL, bitcoin, ^GSPC, EURUSD)." },
                    "kind":   { "type": "string", "enum": ["stock","index","crypto","fx"], "description": "Default stock." }
                  },
                  "required": ["symbol"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? symbol = ReadString(input, "symbol");
        if (string.IsNullOrWhiteSpace(symbol))
            return ToolResult.Error(toolUseId, "show_market needs 'symbol' (e.g. AAPL, bitcoin, ^GSPC).");
        string? kind = ReadString(input, "kind");
        string specJson = MarketBoard.Build(kind ?? "stock", symbol!);
        return await ShowViewTool.RenderSpecAsync(toolUseId, specJson, symbol!.Trim() + " — Live", null, _render, _boardHost, ct)
            .ConfigureAwait(false);
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>The <c>show_weather</c> tool — one-call live weather board (temp + conditions + hourly chart). $0, keyless.</summary>
public sealed class ShowWeatherTool : ITool
{
    public const string ToolName = "show_weather";
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    public ShowWeatherTool(Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        _render = render;
        _boardHost = boardHost;
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show a LIVE weather board: current temperature + conditions + an hourly temperature chart for a " +
                "city, auto-refreshing. Use for \"weather in London\", \"is it raining in Tokyo\", \"what's the " +
                "weather\". Args: 'city' (e.g. London, New York, Tokyo). $0, keyless. Prefer this over show_view " +
                "for weather.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "city": { "type": "string", "description": "City name (e.g. London, New York, Tokyo, Mumbai)." }
                  },
                  "required": ["city"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? city = ReadString(input, "city");
        if (string.IsNullOrWhiteSpace(city))
            return ToolResult.Error(toolUseId, "show_weather needs 'city' (e.g. London, Tokyo).");
        string specJson = WeatherBoard.Build(city!);
        return await ShowViewTool.RenderSpecAsync(toolUseId, specJson, "Weather — " + city!.Trim(), null, _render, _boardHost, ct)
            .ConfigureAwait(false);
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>The <c>show_system</c> tool — one-call live "how's my PC" board (memory gauge + battery + disks + top processes). $0, local.</summary>
public sealed class ShowSystemTool : ITool
{
    public const string ToolName = "show_system";
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    public ShowSystemTool(Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        _render = render;
        _boardHost = boardHost;
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show a LIVE system board: a memory-usage gauge + battery + disk free + a disks table + the top " +
                "memory-using processes, auto-refreshing. Use for \"how's my PC\", \"what's my RAM / memory\", " +
                "\"how much disk space\", \"what's using my memory\", \"system stats\". $0, local, no args.",
            InputSchema: JsonDocument.Parse("""{ "type": "object", "properties": {} }""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
        => await ShowViewTool.RenderSpecAsync(toolUseId, SystemBoard.Build(), "System — this PC", null, _render, _boardHost, ct)
            .ConfigureAwait(false);
}
