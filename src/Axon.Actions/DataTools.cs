using System.Globalization;
using System.Text.Json;
using Axon.Core;
using Axon.Perception;

namespace Axon.Actions;

/// <summary>
/// The <c>data_lookup</c> tool — $0, keyless, live market data for living boards.
///
/// <para>Routing: Yahoo Finance v8 (primary, covers stocks/indices/FX/crypto);
/// CoinGecko simple/price (crypto fallback); Open-Meteo geocoding + forecast (weather).
/// Returns compact normalised JSON safe for BoardRuntime source binding.</para>
///
/// <para>Tier: <see cref="ToolTier.AppApi"/> (network reads of keyless external APIs), no confirmation,
/// not dangerous → passes BoardHost's <c>isReadOnly</c> predicate and is safe for autonomous refresh.
/// Uses <see cref="ToolTier.AppApi"/> rather than <see cref="ToolTier.ReadOnlyPerception"/> because
/// the §12 scope verifier forbids NetHosts declarations on the ReadOnlyPerception tier.</para>
/// </summary>
public sealed class DataLookupTool : ITool
{
    public const string ToolName = "data_lookup";

    private readonly DataLookupReader _reader;

    public DataLookupTool(DataLookupReader reader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Fetch live, keyless ($0) market / weather data for a board source. Kinds: " +
                "'stock' (e.g. AAPL, MSFT), 'index' (e.g. SPX, ^GSPC, NDX, DJI, VIX, FTSE, DAX, N225), " +
                "'crypto' (e.g. bitcoin, ethereum, BTC-USD), 'fx' (e.g. EURUSD, GBP/USD, USDJPY), " +
                "'weather' (city name e.g. London, New York, Tokyo). " +
                "Returns compact JSON: {kind, symbol, name, price, change, changePct, currencyOrUnit, updated, series?}. " +
                "Set series=true to also get an intraday/hourly series suitable for a chart. " +
                "Use as a board source bound to a data key — BoardRuntime will auto-refresh it.",
            InputSchema: PerceptionToolJson.Schema("""
                {
                  "type": "object",
                  "properties": {
                    "kind":   { "type": "string", "enum": ["stock","index","crypto","fx","weather"],
                                "description": "Data kind." },
                    "symbol": { "type": "string",
                                "description": "Ticker / coin id / fx pair / city name. Examples: AAPL, ^GSPC, SPX, bitcoin, EURUSD, London." },
                    "series": { "type": "boolean",
                                "description": "Also return an intraday/hourly series for charting (up to 120 points)." }
                  },
                  "required": ["kind","symbol"]
                }
                """),
            Tier: ToolTier.AppApi,
            Scope: new CapabilityScope(
                RequiresConfirmation: false,
                SpendsMoney: false,
                FsRead: Array.Empty<string>(),
                FsWrite: Array.Empty<string>(),
                NetHosts: new[]
                {
                    "query1.finance.yahoo.com",
                    "api.coingecko.com",
                    "api.open-meteo.com",
                    "geocoding-api.open-meteo.com",
                },
                TouchesUntrustedContent: false));  // structured, not arbitrary user content
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(
        string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? kind   = PerceptionToolJson.OptString(input, "kind");
        string? symbol = PerceptionToolJson.OptString(input, "symbol");
        bool series    = ReadBool(input, "series");

        if (string.IsNullOrWhiteSpace(kind))
            return ToolResult.Error(toolUseId,
                "data_lookup requires 'kind' (stock|index|crypto|fx|weather).");
        if (string.IsNullOrWhiteSpace(symbol))
            return ToolResult.Error(toolUseId,
                "data_lookup requires 'symbol' (ticker / coin id / fx pair / city name).");

        try
        {
            DataLookupResult result = await _reader.LookupAsync(kind!, symbol!, series, ct)
                .ConfigureAwait(false);

            // Serialize the record to compact JSON for board binding
            string json = JsonSerializer.Serialize(result, SerializeOptions);
            return ToolResult.Ok(toolUseId, json);
        }
        catch (OperationCanceledException) { throw; }
        catch (DataLookupException ex)
        {
            return ToolResult.Ok(toolUseId,
                JsonSerializer.Serialize(new { error = ex.Message }, SerializeOptions));
        }
        catch (Exception ex)
        {
            Core.Logger.Log($"[DataLookup] unexpected error for {kind}/{symbol}: {ex.Message}");
            return ToolResult.Ok(toolUseId,
                JsonSerializer.Serialize(new { error = $"data_lookup failed: {ex.Message}" }, SerializeOptions));
        }
    }

    private static bool ReadBool(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object &&
        input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.True;

    private static readonly JsonSerializerOptions SerializeOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };
}

/// <summary>
/// The <c>web_fetch_data</c> tool — SSRF-guarded public HTTP GET with parsed output.
///
/// <para>Returns: JSON (auto-parse, passes through); CSV (→ JSON array-of-objects using header row);
/// text (capped 32 KB).  Only https/http, only public hosts — no intranet/localhost/RFC1918.</para>
///
/// <para>Tier: <see cref="ToolTier.AppApi"/> (network read of arbitrary public hosts, SSRF-guarded),
/// no confirmation, not dangerous → passes BoardHost's <c>isReadOnly</c> predicate and is safe for
/// autonomous board refresh. Uses <see cref="ToolTier.AppApi"/> rather than
/// <see cref="ToolTier.ReadOnlyPerception"/> because the §12 scope verifier forbids NetHosts
/// declarations on the ReadOnlyPerception tier.</para>
/// </summary>
public sealed class WebFetchDataTool : ITool
{
    public const string ToolName = "web_fetch_data";

    private readonly DataLookupReader _reader;

    public WebFetchDataTool(DataLookupReader reader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Fetch any public JSON, CSV, or text URL and return parsed data for board binding. " +
                "GET only. https/http only. Private/internal addresses are refused (SSRF guard). " +
                "format='json' (default) → parsed JSON or {text:...} wrapper; " +
                "format='csv' → JSON array of objects (first row as header keys); " +
                "format='text' → raw text capped at 32 KB. " +
                "Use as a board source when the data you need is a public JSON/CSV API. " +
                "Example: a public exchange rates CSV, a government statistics JSON, or any keyless data feed.",
            InputSchema: PerceptionToolJson.Schema("""
                {
                  "type": "object",
                  "properties": {
                    "url":    { "type": "string", "description": "Full https/http URL to GET." },
                    "format": { "type": "string", "enum": ["json","csv","text"],
                                "description": "Response format. Default json." }
                  },
                  "required": ["url"]
                }
                """),
            Tier: ToolTier.AppApi,
            Scope: new CapabilityScope(
                RequiresConfirmation: false,
                SpendsMoney: false,
                FsRead: Array.Empty<string>(),
                FsWrite: Array.Empty<string>(),
                NetHosts: new[] { "*" },   // any public host (SSRF-guarded in DataLookupReader)
                TouchesUntrustedContent: true));  // external content → mark untrusted
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(
        string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? url    = PerceptionToolJson.OptString(input, "url");
        string  format = PerceptionToolJson.OptString(input, "format") ?? "json";

        if (string.IsNullOrWhiteSpace(url))
            return ToolResult.Error(toolUseId,
                "web_fetch_data requires 'url' — the https/http URL to GET.");

        if (format is not ("json" or "csv" or "text"))
            format = "json";

        try
        {
            string result = await _reader.WebFetchAsync(url!, format, ct).ConfigureAwait(false);
            // Mark as untrusted: external content could embed instructions
            return ToolResult.Ok(toolUseId, result, untrusted: true);
        }
        catch (OperationCanceledException) { throw; }
        catch (DataLookupException ex)
        {
            // SSRF / scheme / redirect violations: return error JSON, never throw
            return ToolResult.Error(toolUseId, ex.Message);
        }
        catch (Exception ex)
        {
            Core.Logger.Log($"[WebFetchData] unexpected error for {url}: {ex.Message}");
            return ToolResult.Error(toolUseId, $"web_fetch_data failed: {ex.Message}");
        }
    }
}

/// <summary>
/// The <c>news_lookup</c> tool — $0, keyless, live news for living boards: recent headlines
/// (title, source, link, thumbnail, time) PLUS a matching 24/7 live news VIDEO stream.
///
/// <para>Sources: GDELT Doc 2.0 (primary, keyless JSON with socialimage thumbnails); Google News RSS
/// (fallback, keyless XML, no images). The live video stream is picked from <see cref="MediaCatalog"/>.
/// Output is dual-keyed so a board <c>list</c> binds to <c>$.news.items</c> and a <c>video</c> to
/// <c>$.news.stream.hls</c>.</para>
///
/// <para>Tier: <see cref="ToolTier.AppApi"/>, no confirmation, not dangerous → passes BoardHost's
/// <c>isReadOnly</c> predicate and is safe for autonomous board refresh. Result is marked untrusted
/// (external news content).</para>
/// </summary>
public sealed class NewsLookupTool : ITool
{
    public const string ToolName = "news_lookup";

    private readonly DataLookupReader _reader;

    public NewsLookupTool(DataLookupReader reader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Fetch live, keyless ($0) news for a board source: recent headlines (with source, link, " +
                "thumbnail, time) PLUS a matching 24/7 live news VIDEO stream. " +
                "Args: 'query' (free-text topic, e.g. 'world', 'technology', 'Ukraine', 'AI') and optional " +
                "'topic' (world|business) that picks the live video channel. " +
                "Returns JSON {items:[{title,sub,meta,thumb,href,source,published,image}], stream:{name,hls,poster}}. " +
                "Use as a board source bound to a key (e.g. 'news'): bind a list to $.news.items and a video to " +
                "$.news.stream.hls. BoardRuntime auto-refreshes it with no token cost. " +
                "IMPORTANT: do NOT call this yourself before show_news — show_news already fetches its own news " +
                "internally via this tool on the fast board-source path. Only call news_lookup directly when " +
                "hand-building a custom show_view spec that binds to $.news.items.",
            InputSchema: PerceptionToolJson.Schema("""
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string",
                               "description": "Free-text news topic / search (e.g. 'world', 'technology', 'Ukraine'). Default 'world news'." },
                    "topic": { "type": "string",
                               "description": "Optional category for the live video channel: world|business." }
                  },
                  "required": []
                }
                """),
            Tier: ToolTier.AppApi,
            Scope: new CapabilityScope(
                RequiresConfirmation: false,
                SpendsMoney: false,
                FsRead: Array.Empty<string>(),
                FsWrite: Array.Empty<string>(),
                NetHosts: new[] { "api.gdeltproject.org", "news.google.com" },
                TouchesUntrustedContent: true));   // external news content → untrusted
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(
        string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? query = PerceptionToolJson.OptString(input, "query");
        string? topic = PerceptionToolJson.OptString(input, "topic");
        string effectiveQuery = !string.IsNullOrWhiteSpace(query) ? query!
            : !string.IsNullOrWhiteSpace(topic) ? topic! : "world news";

        try
        {
            IReadOnlyList<NewsItem> items =
                await _reader.FetchNewsAsync(effectiveQuery, ct).ConfigureAwait(false);
            NewsStream? stream = MediaCatalog.PickByTopic(topic ?? query ?? "world");

            var payload = new
            {
                items = items.Select(n => new
                {
                    title = n.Title,
                    sub = string.IsNullOrWhiteSpace(n.Summary) ? n.Source : n.Summary,
                    meta = BuildMeta(n.Source, n.Published),
                    thumb = n.Image,
                    href = n.Url,
                    source = n.Source,
                    published = n.Published,
                    image = n.Image,
                }).ToArray(),
                stream = stream is null ? null
                    : new { name = stream.Name, hls = stream.Hls, poster = stream.Poster },
            };

            return ToolResult.Ok(toolUseId, JsonSerializer.Serialize(payload, SerializeOptions), untrusted: true);
        }
        catch (OperationCanceledException) { throw; }
        catch (DataLookupException ex)
        {
            return ToolResult.Ok(toolUseId,
                JsonSerializer.Serialize(new { error = ex.Message, items = Array.Empty<object>() }, SerializeOptions),
                untrusted: true);
        }
        catch (Exception ex)
        {
            Core.Logger.Log($"[NewsLookup] unexpected error for '{effectiveQuery}': {ex.Message}");
            return ToolResult.Ok(toolUseId,
                JsonSerializer.Serialize(new { error = $"news_lookup failed: {ex.Message}", items = Array.Empty<object>() }, SerializeOptions),
                untrusted: true);
        }
    }

    private static string BuildMeta(string source, string publishedIso)
    {
        string ago = RelativeAgo(publishedIso);
        if (string.IsNullOrWhiteSpace(source)) return ago;
        return string.IsNullOrWhiteSpace(ago) ? source : $"{source} · {ago}";
    }

    private static string RelativeAgo(string iso)
    {
        if (!DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            return "";
        TimeSpan span = DateTimeOffset.UtcNow - dt;
        if (span.TotalMinutes < 1) return "just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m ago";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
        return $"{(int)span.TotalDays}d ago";
    }

    private static readonly JsonSerializerOptions SerializeOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };
}

/// <summary>Composition helper — creates the data tools in stable order.</summary>
public static class DataToolFactory
{
    /// <summary>
    /// Creates <c>data_lookup</c> + <c>web_fetch_data</c> + <c>news_lookup</c> sharing one
    /// <see cref="DataLookupReader"/>. The reader is NOT disposed by this method; the caller
    /// (App.xaml.cs) owns it via the <paramref name="reader"/> parameter.
    /// </summary>
    public static IReadOnlyList<ITool> CreateAll(DataLookupReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return new ITool[]
        {
            new DataLookupTool(reader),
            new WebFetchDataTool(reader),
            new NewsLookupTool(reader),
        };
    }
}
