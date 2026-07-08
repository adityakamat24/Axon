using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;

namespace Axon;

/// <summary>
/// Server-side builder for the <c>show_portfolio</c> board (workstream C2d): a multi-symbol market board —
/// one live ticker/stat row per symbol via <c>data_lookup</c>, each symbol its OWN declared source
/// (<c>sym0</c>, <c>sym1</c>, …) so <see cref="BoardRuntime"/>'s <c>refresh.all</c> multi-source tick (the
/// C2d blocker fix) can re-run every symbol together on one timer. Mirrors <see cref="MarketBoard"/>'s single-
/// symbol layout, fanned out.
/// </summary>
internal static class PortfolioBoard
{
    /// <summary>Hard cap on symbols per board — matches <c>BoardSpec</c>'s MaxSources (8).</summary>
    public const int MaxSymbols = 8;

    /// <summary>
    /// Known crypto tickers classified as <c>kind:"crypto"</c> for <c>data_lookup</c>; mirrors the exact
    /// symbol⇒CoinGecko-id map <c>DataLookupReader.FetchCoinGeckoAsync</c> already recognizes (btc/eth/sol/
    /// bnb/xrp), so a plain "BTC" resolves the same way here as it would through show_market. Anything not
    /// on this list or index-prefixed defaults to "stock" — a deliberately small, explicit set rather than a
    /// guessing heuristic (an unrecognized symbol just renders as a stock lookup, which fails predictably).
    /// </summary>
    private static readonly HashSet<string> KnownCrypto =
        new(StringComparer.OrdinalIgnoreCase) { "BTC", "ETH", "SOL", "BNB", "XRP" };

    /// <summary>Classifies a bare symbol into a <c>data_lookup</c> kind (index/crypto/stock).</summary>
    internal static string InferKind(string symbol)
    {
        string s = symbol.Trim();
        if (s.StartsWith("^", StringComparison.Ordinal)) return "index";
        return KnownCrypto.Contains(s) ? "crypto" : "stock";
    }

    /// <summary>
    /// Builds the live portfolio BoardSpec: one consolidated ticker row (price + change % delta styling,
    /// requirement 3) plus a per-symbol key-stats section, both bound to the symbol's own <c>symN</c> source.
    /// </summary>
    public static string Build(IReadOnlyList<string> symbols)
    {
        IReadOnlyList<string> syms = (symbols.Count > 0 ? symbols : DefaultSymbols)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Take(MaxSymbols)
            .ToArray();
        if (syms.Count == 0) syms = DefaultSymbols;

        var sources = new JsonObject();
        var dataSeed = new JsonObject();
        var tickerItems = new JsonArray();
        var body = new JsonArray();
        int span = Math.Clamp(12 / syms.Count, 2, 6);

        for (int i = 0; i < syms.Count; i++)
        {
            string sym = syms[i].Trim();
            string key = "sym" + i;
            string kind = InferKind(sym);

            sources[key] = new JsonObject
            {
                ["tool"] = "data_lookup",
                ["args"] = new JsonObject { ["kind"] = kind, ["symbol"] = sym },
            };
            dataSeed[key] = new JsonObject();

            tickerItems.Add(new JsonObject
            {
                ["label"] = sym,
                ["value"] = $"$.{key}.price",
                ["delta"] = $"$.{key}.changePct",
            });

            body.Add(new JsonObject
            {
                ["t"] = "section",
                ["title"] = sym,
                ["span"] = span,
                ["rows"] = 2,
                ["body"] = new JsonArray
                {
                    new JsonObject { ["t"] = "stat", ["label"] = "Price", ["value"] = $"$.{key}.price",
                        ["unit"] = $"$.{key}.currencyOrUnit", ["span"] = 12 },
                    new JsonObject { ["t"] = "stat", ["label"] = "Change %", ["value"] = $"$.{key}.changePct",
                        ["span"] = 12 },
                },
            });
        }

        // The ticker row (delta styling, requirement 3) goes FIRST — prepend after the loop so its
        // items array (built alongside each per-symbol section above) is already complete.
        body.Insert(0, new JsonObject { ["t"] = "ticker", ["span"] = 12, ["items"] = tickerItems });

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = "Portfolio",
            ["mode"] = "board",
            ["sources"] = sources,
            // refresh.all (WORKSTREAM C2d): re-runs EVERY symN source on each tick — omitting "source" so
            // this spec passes BoardSpec's current (unmodified) refresh validation unchanged; BoardRuntime's
            // refresh.all handling (not BoardSpec) is what actually reruns every declared source.
            ["refresh"] = new JsonObject { ["all"] = true, ["intervalSec"] = 60 },
            ["data"] = dataSeed,
            ["body"] = body,
        };
        return spec.ToJsonString();
    }

    internal static readonly IReadOnlyList<string> DefaultSymbols = new[] { "BTC", "ETH", "SPY" };
}

/// <summary>The <c>show_portfolio</c> tool — one-call live multi-symbol market board. $0, keyless.</summary>
public sealed class ShowPortfolioTool : ITool
{
    public const string ToolName = "show_portfolio";
    private readonly AppSettings _settings;
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    public ShowPortfolioTool(AppSettings settings, Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        ArgumentNullException.ThrowIfNull(render);
        _render = render;
        _boardHost = boardHost;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show a LIVE multi-symbol portfolio board: a scrolling ticker + per-symbol price/change stats " +
                "for several stocks/crypto/indices at once, auto-refreshing every 60 s. Use for \"show my " +
                "portfolio\", \"track my watchlist\", \"how are my stocks doing\". Args: 'symbols' (optional " +
                "comma-separated list, e.g. \"BTC,ETH,AAPL\" — up to 8; omit to use your saved default). " +
                "$0, keyless.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "symbols": { "type": "string", "description": "Comma-separated tickers/coins (e.g. 'BTC,ETH,AAPL'), up to 8. Omit for your saved default." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? raw = ReadString(input, "symbols");
        IReadOnlyList<string> symbols = ParseSymbols(raw);
        if (symbols.Count == 0)
            symbols = ParseSymbols(_settings.PortfolioSymbols);
        if (symbols.Count == 0)
            symbols = PortfolioBoard.DefaultSymbols;

        string specJson = PortfolioBoard.Build(symbols);
        return ShowViewTool.RenderSpecAsync(toolUseId, specJson, "Portfolio", pinTrimmed: null, _render, _boardHost, ct);
    }

    /// <summary>Splits a comma-separated symbols string into trimmed, upper-cased, capped tickers.</summary>
    internal static IReadOnlyList<string> ParseSymbols(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToUpperInvariant())
            .Take(PortfolioBoard.MaxSymbols)
            .ToArray();
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
