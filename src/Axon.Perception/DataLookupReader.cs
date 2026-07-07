using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Axon.Perception;

// ─── Shared result types ──────────────────────────────────────────────────────

/// <summary>
/// Normalised market snapshot returned by <see cref="DataLookupReader"/>.
/// Always compact JSON so board binding stays cheap.
/// </summary>
public sealed record DataLookupResult(
    string Kind,
    string Symbol,
    string? Name,
    double? Price,          // numeric value (null if unavailable)
    double? Change,
    double? ChangePct,
    string CurrencyOrUnit,
    string Updated,         // ISO-8601 UTC string
    IReadOnlyList<DataPoint>? Series = null,  // up to 120 OHLCV/V candles or {t,v} points
    IReadOnlyList<WeatherDay>? Daily = null);  // weather only: 7-day forecast

/// <summary>One day of a weather forecast (weather kind only).</summary>
public sealed record WeatherDay(string Date, double Max, double Min, string Cond);

/// <summary>A single time-series point for charting. All numeric fields are optional so the same type covers both OHLCV candles and simple value series.</summary>
public sealed record DataPoint(
    long T,     // unix seconds
    double? O = null, double? H = null, double? L = null, double? C = null,
    double? V = null);

/// <summary>A single news article from <see cref="DataLookupReader.FetchNewsAsync"/>.
/// <c>Image</c> is null when the source has none (e.g. the RSS fallback) or is non-https.</summary>
public sealed record NewsItem(
    string Title,
    string Url,
    string Source,        // publisher domain / name
    string? Image,        // https thumbnail or null
    string Published,     // ISO-8601 UTC, or "" when unknown
    string? Summary);

// ─── Exception ───────────────────────────────────────────────────────────────

/// <summary>Thrown when a data lookup is refused or fails after fallback.</summary>
public sealed class DataLookupException : Exception
{
    public DataLookupException(string message) : base(message) { }
    public DataLookupException(string message, Exception inner) : base(message, inner) { }
}

// ─── Reader ──────────────────────────────────────────────────────────────────

/// <summary>
/// Keyless, $0 market data reader.  Routes by kind:
/// <list type="bullet">
///   <item><b>stock / index / fx / crypto</b> → Yahoo Finance v8 chart API (primary, covers all four kinds).</item>
///   <item><b>crypto</b> → CoinGecko simple/price (fallback when Yahoo fails).</item>
///   <item><b>weather</b> → Open-Meteo geocoding + forecast (keyless, always free).</item>
///   <item><b>web_fetch_data</b> → generic SSRF-guarded GET with CSV/JSON/text parsing.</item>
/// </list>
///
/// <para>The public constructor owns a hardened <see cref="HttpClient"/> with the SSRF
/// <c>ConnectCallback</c> (same pattern as <see cref="WebReader"/>).  An internal constructor
/// accepts an injected client for offline unit tests.</para>
/// </summary>
public sealed class DataLookupReader : IDisposable
{
    // ── Constants ─────────────────────────────────────────────────────────────

    private const int TimeoutSeconds = 12; // 8s was too tight on a cold DNS+TLS handshake → spurious "couldn't fetch"; news has its own 6s per-source bound
    private const int MaxSeriesPoints = 120;
    private const int MaxNewsItems = 15;
    private const int MaxBodyBytes = 1024 * 1024;       // 1 MB cap for web_fetch_data
    private const int MaxTextBytes = 32 * 1024;         // 32 KB cap for text responses
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36";

    // Yahoo Finance v8 chart API — the universal primary
    private const string YahooChartBase = "https://query1.finance.yahoo.com/v8/finance/chart/";

    // CoinGecko free tier — crypto fallback
    private const string CoinGeckoSimplePrice = "https://api.coingecko.com/api/v3/simple/price";

    // Open-Meteo — weather (geocoding + forecast)
    private const string OpenMeteoGeo = "https://geocoding-api.open-meteo.com/v1/search";
    private const string OpenMeteoForecast = "https://api.open-meteo.com/v1/forecast";

    // GDELT Doc 2.0 — keyless news (JSON, includes socialimage thumbnails); Google News RSS fallback
    private const string GdeltDocApi = "https://api.gdeltproject.org/api/v2/doc/doc";
    private const string GoogleNewsRssApi = "https://news.google.com/rss/search";

    // ── State ─────────────────────────────────────────────────────────────────

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    // ── Constructors ─────────────────────────────────────────────────────────

    /// <summary>Production constructor: owns a hardened <see cref="HttpClient"/> with the SSRF guard.</summary>
    public DataLookupReader()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,                      // manual redirect + re-validate each hop
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(TimeoutSeconds),
            ConnectCallback = SsrfGuardedConnectAsync,
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json,text/csv,text/plain,*/*;q=0.8");
        _ownsHttp = true;
    }

    /// <summary>Test/DI seam: inject an <see cref="HttpClient"/> over a fake transport.</summary>
    internal DataLookupReader(HttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _ownsHttp = false;
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Fetches a normalised market snapshot.
    /// <para>kind: "stock" | "index" | "crypto" | "fx" | "weather"</para>
    /// <para>symbol: ticker / coin-id / city name / fx pair (e.g. "^GSPC", "bitcoin", "EURUSD=X", "London")</para>
    /// <para>series: when true, fills <see cref="DataLookupResult.Series"/> with up to 120 intraday bars.</para>
    /// </summary>
    public async Task<DataLookupResult> LookupAsync(
        string kind, string symbol, bool series = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(kind))
            throw new DataLookupException("kind is required (stock|index|crypto|fx|weather).");
        if (string.IsNullOrWhiteSpace(symbol))
            throw new DataLookupException("symbol is required.");

        return kind.ToLowerInvariant() switch
        {
            "weather" => await FetchWeatherAsync(symbol.Trim(), series, ct).ConfigureAwait(false),
            "crypto"  => await FetchYahooAsync(symbol.Trim(), "crypto", series, ct,
                              fallback: () => FetchCoinGeckoAsync(symbol.Trim(), ct)).ConfigureAwait(false),
            "fx"      => await FetchYahooAsync(NormalizeFxSymbol(symbol.Trim()), "fx", series, ct).ConfigureAwait(false),
            "stock"   => await FetchYahooAsync(NormalizeStockSymbol(symbol.Trim()), "stock", series, ct).ConfigureAwait(false),
            "index"   => await FetchYahooAsync(NormalizeIndexSymbol(symbol.Trim()), "index", series, ct).ConfigureAwait(false),
            _         => throw new DataLookupException($"Unknown kind '{kind}'. Use stock|index|crypto|fx|weather."),
        };
    }

    /// <summary>
    /// Performs a SSRF-guarded HTTP GET and returns the response as JSON (auto-parse), CSV (→ array of objects),
    /// or text (capped 32 KB).  Only https/http, only public hosts.  Up to 5 redirects, each re-validated.
    /// </summary>
    public async Task<string> WebFetchAsync(
        string url, string format = "json", CancellationToken ct = default)
    {
        Uri uri = ParseHttpUrl(url);
        int hops = 0;

        while (true)
        {
            if (hops++ > 5)
                throw new DataLookupException("Too many redirects.");

            await ResolveAndValidateAsync(uri.Host, ct).ConfigureAwait(false);

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (IsRedirect(resp.StatusCode) && resp.Headers.Location is { } loc)
            {
                var next = new Uri(uri, loc);
                uri = ParseHttpUrl(next.ToString()); // re-checks scheme
                continue;
            }

            resp.EnsureSuccessStatusCode();

            byte[] raw = await ReadCappedAsync(resp.Content, MaxBodyBytes, ct).ConfigureAwait(false);

            // Detect format from content-type when caller says "json" or "text"
            string? mime = resp.Content.Headers.ContentType?.MediaType;
            string effectiveFormat = format.ToLowerInvariant();
            if (effectiveFormat == "json" && mime is "text/csv")
                effectiveFormat = "csv";

            return effectiveFormat switch
            {
                "csv"  => CsvToJson(Encoding.UTF8.GetString(raw, 0, Math.Min(raw.Length, MaxTextBytes))),
                "json" => NormalizeJsonBody(Encoding.UTF8.GetString(raw, 0, Math.Min(raw.Length, MaxBodyBytes))),
                _      => Encoding.UTF8.GetString(raw, 0, Math.Min(raw.Length, MaxTextBytes)),
            };
        }
    }

    // ── Yahoo Finance v8 ──────────────────────────────────────────────────────

    private async Task<DataLookupResult> FetchYahooAsync(
        string ticker, string kind, bool series, CancellationToken ct,
        Func<Task<DataLookupResult>>? fallback = null)
    {
        // Try Yahoo; if it fails AND a fallback is provided, use that instead.
        try
        {
            string encoded = Uri.EscapeDataString(ticker);
            // 1d range with 5m interval gives ~78 bars; good for intraday charting.
            string url = $"{YahooChartBase}{encoded}?range=1d&interval=5m";

            await ResolveAndValidateAsync("query1.finance.yahoo.com", ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            resp.EnsureSuccessStatusCode();
            byte[] raw = await ReadCappedAsync(resp.Content, MaxBodyBytes, ct).ConfigureAwait(false);
            string json = Encoding.UTF8.GetString(raw);
            return ParseYahooChart(json, ticker, kind, series);
        }
        catch (DataLookupException) { throw; }
        catch (Exception ex) when (fallback is not null)
        {
            Core.Logger.Log($"[DataLookup] Yahoo failed for '{ticker}': {ex.Message} — trying fallback");
            return await fallback().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new DataLookupException($"Data fetch failed for '{ticker}': {ex.Message}", ex);
        }
    }

    /// <summary>Parses the Yahoo Finance v8 chart JSON into a normalised result. Internal for testing.</summary>
    internal static DataLookupResult ParseYahooChart(string json, string ticker, string kind, bool series)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // Top-level error check
        if (root.TryGetProperty("chart", out var chart) &&
            chart.TryGetProperty("error", out var err) &&
            err.ValueKind != JsonValueKind.Null)
        {
            string errMsg = err.TryGetProperty("description", out var d) ? d.GetString() ?? "unknown" : "unknown";
            throw new DataLookupException($"Yahoo Finance error for '{ticker}': {errMsg}");
        }

        if (!root.TryGetProperty("chart", out chart) ||
            !chart.TryGetProperty("result", out var result) ||
            result.ValueKind != JsonValueKind.Array ||
            result.GetArrayLength() == 0)
        {
            throw new DataLookupException($"No data returned for '{ticker}' (symbol may be invalid or market is closed).");
        }

        var r = result[0];
        var meta = r.GetProperty("meta");

        double price = meta.TryGetProperty("regularMarketPrice", out var rmp)
            ? rmp.GetDouble()
            : throw new DataLookupException($"No price field for '{ticker}'.");

        double prevClose = meta.TryGetProperty("chartPreviousClose", out var pcc)
            ? pcc.GetDouble()
            : meta.TryGetProperty("previousClose", out var pc)
                ? pc.GetDouble()
                : price;

        double change = price - prevClose;
        double changePct = prevClose != 0 ? change / prevClose * 100 : 0;

        string name = meta.TryGetProperty("longName", out var ln)
            ? ln.GetString() ?? ""
            : meta.TryGetProperty("shortName", out var sn)
                ? sn.GetString() ?? ""
                : ticker;

        string currency = meta.TryGetProperty("currency", out var cur)
            ? cur.GetString() ?? "USD"
            : "USD";

        long updatedUnix = meta.TryGetProperty("regularMarketTime", out var rmt)
            ? rmt.GetInt64()
            : DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        string updated = DateTimeOffset.FromUnixTimeSeconds(updatedUnix)
            .UtcDateTime.ToString("o", CultureInfo.InvariantCulture);

        // Series (timestamps + OHLCV arrays from the indicators object)
        IReadOnlyList<DataPoint>? dataPoints = null;
        if (series &&
            r.TryGetProperty("timestamp", out var timestamps) &&
            r.TryGetProperty("indicators", out var indicators) &&
            timestamps.ValueKind == JsonValueKind.Array &&
            timestamps.GetArrayLength() > 0)
        {
            dataPoints = ParseYahooSeries(timestamps, indicators);
        }

        return new DataLookupResult(
            Kind: kind,
            Symbol: ticker,
            Name: string.IsNullOrWhiteSpace(name) ? null : name,
            Price: price,
            Change: change,
            ChangePct: changePct,
            CurrencyOrUnit: currency,
            Updated: updated,
            Series: dataPoints);
    }

    private static IReadOnlyList<DataPoint> ParseYahooSeries(JsonElement timestamps, JsonElement indicators)
    {
        var ts = timestamps.EnumerateArray().Select(e => e.GetInt64()).ToArray();

        // quote[0] carries open/high/low/close/volume arrays (parallel to timestamps; nulls for missing bars)
        double?[]? opens = null, highs = null, lows = null, closes = null;
        if (indicators.TryGetProperty("quote", out var quoteArr) &&
            quoteArr.GetArrayLength() > 0)
        {
            var q = quoteArr[0];
            opens  = NullableDoubleArray(q, "open");
            highs  = NullableDoubleArray(q, "high");
            lows   = NullableDoubleArray(q, "low");
            closes = NullableDoubleArray(q, "close");
        }

        var points = new List<DataPoint>(Math.Min(ts.Length, MaxSeriesPoints));
        int limit = Math.Min(ts.Length, MaxSeriesPoints);
        for (int i = 0; i < limit; i++)
        {
            // Skip all-null bars (market gap / pre/post)
            double? c = closes?[i];
            if (c is null) continue;

            points.Add(new DataPoint(
                T: ts[i],
                O: opens?[i],
                H: highs?[i],
                L: lows?[i],
                C: c,
                V: null));
        }
        return points;
    }

    private static double?[] NullableDoubleArray(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<double?>();
        return arr.EnumerateArray()
            .Select(e => e.ValueKind == JsonValueKind.Null ? (double?)null : e.GetDouble())
            .ToArray();
    }

    // ── CoinGecko fallback ────────────────────────────────────────────────────

    private async Task<DataLookupResult> FetchCoinGeckoAsync(string coinId, CancellationToken ct)
    {
        // coingecko ids are lowercase (bitcoin, ethereum, solana, …)
        string id = coinId.ToLowerInvariant()
            .Replace("btc", "bitcoin")
            .Replace("eth", "ethereum")
            .Replace("sol", "solana")
            .Replace("bnb", "binancecoin")
            .Replace("xrp", "ripple");

        string url = $"{CoinGeckoSimplePrice}?ids={Uri.EscapeDataString(id)}&vs_currencies=usd&include_24hr_change=true";

        await ResolveAndValidateAsync("api.coingecko.com", ct).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        resp.EnsureSuccessStatusCode();
        byte[] raw = await ReadCappedAsync(resp.Content, MaxBodyBytes, ct).ConfigureAwait(false);
        return ParseCoinGecko(Encoding.UTF8.GetString(raw), coinId);
    }

    /// <summary>Parses CoinGecko simple/price JSON. Internal for testing.</summary>
    internal static DataLookupResult ParseCoinGecko(string json, string originalSymbol)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Object || !root.EnumerateObject().Any())
            throw new DataLookupException($"CoinGecko returned no data for '{originalSymbol}'. " +
                "Check the coin id (e.g. 'bitcoin', 'ethereum', 'solana').");

        // First entry — CoinGecko id → {usd, usd_24h_change}
        var first = root.EnumerateObject().First();
        string id = first.Name;
        var data = first.Value;

        double price = data.TryGetProperty("usd", out var usdEl) ? usdEl.GetDouble() : 0;
        double changePct = data.TryGetProperty("usd_24h_change", out var chEl) ? chEl.GetDouble() : 0;
        double change = price * changePct / 100;

        return new DataLookupResult(
            Kind: "crypto",
            Symbol: originalSymbol,
            Name: id,
            Price: price,
            Change: change,
            ChangePct: changePct,
            CurrencyOrUnit: "USD",
            Updated: DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
    }

    // ── Open-Meteo weather ────────────────────────────────────────────────────

    private async Task<DataLookupResult> FetchWeatherAsync(string place, bool series, CancellationToken ct)
    {
        // Step 1: geocode the place name
        (double lat, double lon, string resolvedName) = await GeoCodeAsync(place, ct).ConfigureAwait(false);

        // Step 2: fetch forecast with current_weather + optional hourly temps
        string forecastUrl = $"{OpenMeteoForecast}?latitude={lat.ToString(CultureInfo.InvariantCulture)}" +
            $"&longitude={lon.ToString(CultureInfo.InvariantCulture)}" +
            "&current_weather=true&hourly=temperature_2m,precipitation_probability,windspeed_10m" +
            "&daily=temperature_2m_max,temperature_2m_min,weathercode" +
            "&temperature_unit=celsius&windspeed_unit=kmh&forecast_days=7";

        await ResolveAndValidateAsync("api.open-meteo.com", ct).ConfigureAwait(false);
        using var req2 = new HttpRequestMessage(HttpMethod.Get, new Uri(forecastUrl));
        using var resp2 = await _http.SendAsync(req2, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        resp2.EnsureSuccessStatusCode();
        byte[] raw2 = await ReadCappedAsync(resp2.Content, MaxBodyBytes, ct).ConfigureAwait(false);
        return ParseOpenMeteo(Encoding.UTF8.GetString(raw2), place, resolvedName, series);
    }

    private async Task<(double lat, double lon, string name)> GeoCodeAsync(string place, CancellationToken ct)
    {
        string url = $"{OpenMeteoGeo}?name={Uri.EscapeDataString(place)}&count=1&language=en&format=json";
        await ResolveAndValidateAsync("geocoding-api.open-meteo.com", ct).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        resp.EnsureSuccessStatusCode();
        byte[] raw = await ReadCappedAsync(resp.Content, MaxBodyBytes, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(raw));
        var root = doc.RootElement;

        if (!root.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array ||
            results.GetArrayLength() == 0)
        {
            throw new DataLookupException($"Location '{place}' not found. Use a city name (e.g. 'London', 'New York', 'Tokyo').");
        }

        var first = results[0];
        double lat = first.GetProperty("latitude").GetDouble();
        double lon = first.GetProperty("longitude").GetDouble();
        string name = first.TryGetProperty("name", out var n) ? n.GetString() ?? place : place;
        if (first.TryGetProperty("country_code", out var cc))
            name += $", {cc.GetString()}";
        return (lat, lon, name);
    }

    /// <summary>Parses Open-Meteo forecast JSON. Internal for testing.</summary>
    internal static DataLookupResult ParseOpenMeteo(string json, string symbol, string name, bool series)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("current_weather", out var cw))
            throw new DataLookupException("Open-Meteo response missing current_weather.");

        double temp = cw.GetProperty("temperature").GetDouble();
        double wind = cw.GetProperty("windspeed").GetDouble();
        int code = cw.TryGetProperty("weathercode", out var wc) ? wc.GetInt32() : 0;
        string timeStr = cw.TryGetProperty("time", out var t) ? t.GetString() ?? "" : "";

        // Compose a compact "price" = temperature so boards can bind to $.weather.price as a number
        // Extra info in the name field for display
        string descr = WmoDescription(code);
        string displayName = $"{name} — {descr}, wind {wind:0} km/h";

        // Series: hourly temperature for the day
        IReadOnlyList<DataPoint>? dataPoints = null;
        if (series &&
            root.TryGetProperty("hourly", out var hourly) &&
            hourly.TryGetProperty("time", out var times) &&
            hourly.TryGetProperty("temperature_2m", out var temps) &&
            times.ValueKind == JsonValueKind.Array)
        {
            var pts = new List<DataPoint>();
            var tArr = times.EnumerateArray().ToArray();
            var vArr = temps.EnumerateArray().ToArray();
            // forecast_days=7 returns 168 hourly points; keep the hourly chart to ~today (first 24h).
            int limit = Math.Min(tArr.Length, Math.Min(24, MaxSeriesPoints));
            for (int i = 0; i < limit; i++)
            {
                string iso = tArr[i].GetString() ?? "";
                if (!DateTime.TryParse(iso, null, DateTimeStyles.AssumeLocal, out var dt)) continue;
                double v = vArr[i].ValueKind == JsonValueKind.Null ? 0 : vArr[i].GetDouble();
                pts.Add(new DataPoint(T: new DateTimeOffset(dt).ToUnixTimeSeconds(), V: v));
            }
            if (pts.Count > 0) dataPoints = pts;
        }

        // 7-day daily forecast (high/low/condition) — for the weather board's forecast strip.
        IReadOnlyList<WeatherDay>? daily = ParseDailyForecast(root);

        return new DataLookupResult(
            Kind: "weather",
            Symbol: symbol,
            Name: displayName,
            Price: temp,
            Change: null,
            ChangePct: null,
            CurrencyOrUnit: "°C",
            Updated: string.IsNullOrWhiteSpace(timeStr)
                ? DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
                : timeStr,
            Series: dataPoints,
            Daily: daily);
    }

    /// <summary>Parses Open-Meteo's <c>daily</c> block into a 7-day high/low/condition list (null if absent).</summary>
    private static IReadOnlyList<WeatherDay>? ParseDailyForecast(JsonElement root)
    {
        if (!root.TryGetProperty("daily", out var d) ||
            !d.TryGetProperty("time", out var dt) || dt.ValueKind != JsonValueKind.Array ||
            !d.TryGetProperty("temperature_2m_max", out var dMax) ||
            !d.TryGetProperty("temperature_2m_min", out var dMin))
            return null;

        var dtArr = dt.EnumerateArray().ToArray();
        var maxArr = dMax.EnumerateArray().ToArray();
        var minArr = dMin.EnumerateArray().ToArray();
        JsonElement[]? codeArr = d.TryGetProperty("weathercode", out var dCode) && dCode.ValueKind == JsonValueKind.Array
            ? dCode.EnumerateArray().ToArray() : null;

        var days = new List<WeatherDay>();
        int n = Math.Min(dtArr.Length, Math.Min(maxArr.Length, minArr.Length));
        for (int i = 0; i < n; i++)
        {
            string iso = dtArr[i].GetString() ?? "";
            string label = DateTime.TryParse(iso, null, DateTimeStyles.AssumeLocal, out var day)
                ? day.ToString("ddd d MMM", CultureInfo.InvariantCulture) : iso;
            double mx = maxArr[i].ValueKind == JsonValueKind.Number ? maxArr[i].GetDouble() : 0;
            double mn = minArr[i].ValueKind == JsonValueKind.Number ? minArr[i].GetDouble() : 0;
            int wcode = codeArr != null && i < codeArr.Length && codeArr[i].ValueKind == JsonValueKind.Number
                ? codeArr[i].GetInt32() : 0;
            days.Add(new WeatherDay(label, Math.Round(mx, 1), Math.Round(mn, 1), WmoDescription(wcode)));
        }
        return days.Count > 0 ? days : null;
    }

    private static string WmoDescription(int code) => code switch
    {
        0                   => "Clear sky",
        1 or 2              => "Mainly clear",
        3                   => "Overcast",
        45 or 48            => "Fog",
        51 or 53 or 55      => "Drizzle",
        61 or 63 or 65      => "Rain",
        71 or 73 or 75      => "Snow",
        80 or 81 or 82      => "Showers",
        95                  => "Thunderstorm",
        96 or 99            => "Thunderstorm with hail",
        _                   => $"Code {code}",
    };

    // ── News (Google News RSS primary; GDELT Doc 2.0 best-effort fallback) ─────

    /// <summary>
    /// Fetches up to ~15 recent news items for a query. Google News RSS is PRIMARY (keyless, reliable,
    /// fast); GDELT Doc 2.0 (keyless JSON, has socialimage thumbnails) is the best-effort fallback —
    /// GDELT rate-limits to 1 req/5s and returns a plain-text throttle notice, so it is a poor primary.
    /// Each source is bounded to 6 s and is best-effort: a slow/failed source returns empty rather than
    /// throwing, so a headline fetch can NEVER blank a board. Only genuine caller cancellation propagates.
    /// </summary>
    public async Task<IReadOnlyList<NewsItem>> FetchNewsAsync(string query, CancellationToken ct = default)
    {
        string q = string.IsNullOrWhiteSpace(query) ? "world news" : query.Trim();

        var rss = await TryFetchNewsAsync(
            $"{GoogleNewsRssApi}?q={Uri.EscapeDataString(q)}&hl=en-US&gl=US&ceid=US:en",
            "news.google.com", ParseGoogleNewsRss, "Google News RSS", q, ct).ConfigureAwait(false);
        if (rss.Count > 0) return rss;

        return await TryFetchNewsAsync(
            $"{GdeltDocApi}?query={Uri.EscapeDataString(q)}&mode=ArtList&maxrecords={MaxNewsItems}&format=json&sort=DateDesc",
            "api.gdeltproject.org", ParseGdelt, "GDELT", q, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Best-effort SSRF-guarded GET + parse for a news source, bounded to 6 s. Returns empty (never
    /// throws) on timeout/error/throttle; only a genuine CALLER cancellation (<paramref name="ct"/>)
    /// propagates. This is what stops a slow source from cancelling the whole board refresh.
    /// </summary>
    private async Task<IReadOnlyList<NewsItem>> TryFetchNewsAsync(
        string url, string host, Func<string, IReadOnlyList<NewsItem>> parse,
        string label, string q, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            await ResolveAndValidateAsync(host, cts.Token).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            byte[] raw = await ReadCappedAsync(resp.Content, MaxBodyBytes, cts.Token).ConfigureAwait(false);
            return parse(Encoding.UTF8.GetString(raw));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // genuine caller cancellation — propagate
        }
        catch (Exception ex)
        {
            Core.Logger.Log($"[News] {label} failed for '{q}': {ex.Message}");
            return Array.Empty<NewsItem>();
        }
    }

    /// <summary>Parses GDELT Doc 2.0 ArtList JSON into news items. Internal for testing. https images only.</summary>
    internal static IReadOnlyList<NewsItem> ParseGdelt(string json)
    {
        var list = new List<NewsItem>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("articles", out var arts) ||
            arts.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var a in arts.EnumerateArray())
        {
            string? title = a.TryGetProperty("title", out var t) ? t.GetString() : null;
            string? url   = a.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(url)) continue;

            string source = a.TryGetProperty("domain", out var d) ? d.GetString() ?? "" : "";
            string? image = a.TryGetProperty("socialimage", out var si) ? si.GetString() : null;
            if (string.IsNullOrWhiteSpace(image) ||
                !image!.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                image = null;   // https-only thumbnails (mixed-content / privacy guard)
            string published = a.TryGetProperty("seendate", out var sd)
                ? ParseGdeltDate(sd.GetString() ?? "") : "";

            list.Add(new NewsItem(title!.Trim(), url!.Trim(), source, image, published, null));
            if (list.Count >= MaxNewsItems) break;
        }
        return list;
    }

    /// <summary>Parses Google News RSS XML into news items (no images). Internal for testing.</summary>
    internal static IReadOnlyList<NewsItem> ParseGoogleNewsRss(string xml)
    {
        var list = new List<NewsItem>();
        try
        {
            var xdoc = XDocument.Parse(xml);
            foreach (var item in xdoc.Descendants("item"))
            {
                string title = (string?)item.Element("title") ?? "";
                string link  = (string?)item.Element("link") ?? "";
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(link)) continue;
                string source = (string?)item.Element("source") ?? "";
                // Google News titles are "Headline - Publisher"; drop the redundant trailing publisher.
                if (source.Length > 0 && title.EndsWith(" - " + source, StringComparison.Ordinal))
                    title = title[..^(source.Length + 3)].TrimEnd();
                string published = ParseRssDate((string?)item.Element("pubDate") ?? "");
                list.Add(new NewsItem(title.Trim(), link.Trim(), source, null, published, null));
                if (list.Count >= MaxNewsItems) break;
            }
        }
        catch { /* malformed feed → return what we have */ }
        return list;
    }

    /// <summary>GDELT seendate "yyyyMMddTHHmmssZ" → ISO-8601 UTC (or "" if unparseable).</summary>
    internal static string ParseGdeltDate(string seendate)
    {
        if (DateTimeOffset.TryParseExact(seendate, "yyyyMMdd'T'HHmmss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            return dt.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);
        return "";
    }

    /// <summary>RSS pubDate (RFC-1123) → ISO-8601 UTC (or "" if unparseable).</summary>
    internal static string ParseRssDate(string pubDate)
    {
        if (DateTimeOffset.TryParse(pubDate, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            return dt.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);
        return "";
    }

    // ── Symbol normalisation ──────────────────────────────────────────────────

    /// <summary>Normalises stock symbols: lowercase → uppercase, add .US for bare US tickers heuristic.</summary>
    internal static string NormalizeStockSymbol(string s)
    {
        s = s.ToUpperInvariant();
        // If the user passes a bare ticker with no dot or exchange suffix, it's likely a US stock —
        // Yahoo handles both "AAPL" and "AAPL.US" so no transform needed; Yahoo is fine with plain tickers.
        return s;
    }

    /// <summary>Normalises index symbols: strip leading ^ if accidentally doubled, prepend ^ for known bare index names.</summary>
    internal static string NormalizeIndexSymbol(string s)
    {
        s = s.ToUpperInvariant().TrimStart('^');
        // Well-known index aliases
        return s switch
        {
            "SPX" or "SP500" or "S&P" or "S&P500" => "^GSPC",
            "NDX" or "NASDAQ" or "NASDAQ100"       => "^IXIC",
            "DJI" or "DOW" or "DJIA"               => "^DJI",
            "FTSE" or "FTSE100"                    => "^FTSE",
            "DAX"                                  => "^GDAXI",
            "NIKKEI" or "N225"                     => "^N225",
            "VIX"                                  => "^VIX",
            "GSPC"                                 => "^GSPC",
            _                                      => "^" + s, // prepend caret for everything else
        };
    }

    /// <summary>
    /// Normalises FX pair symbols for Yahoo Finance (e.g. "EURUSD" → "EURUSD=X",
    /// "EUR/USD" → "EURUSD=X"). Already-correct symbols with "=X" pass through.
    /// </summary>
    internal static string NormalizeFxSymbol(string s)
    {
        s = s.ToUpperInvariant().Replace("/", "").Replace("-", "").Replace(" ", "");
        if (s.EndsWith("=X", StringComparison.Ordinal))
            return s;
        return s + "=X";
    }

    // ── SSRF guard (reused from WebReader pattern) ────────────────────────────

    /// <summary>
    /// Parses and validates a user/model-supplied URL: absolute, http/https only.
    /// Also rejects hostnames with blocked TLDs and literal private IPs in the URL host.
    /// </summary>
    internal static Uri ParseHttpUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new DataLookupException("Empty URL.");
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
            throw new DataLookupException($"Not a valid absolute URL: '{url}'.");
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new DataLookupException($"Refused scheme '{uri.Scheme}' — only http and https are allowed.");

        // Reject obviously-internal hostnames without DNS resolution (fast path)
        string host = uri.Host.ToLowerInvariant();
        if (host is "localhost")
            throw new DataLookupException("Refused: localhost is not allowed.");
        if (host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal) ||
            host.EndsWith(".invalid", StringComparison.Ordinal))
            throw new DataLookupException($"Refused: hostname '{uri.Host}' has a reserved/local TLD.");

        // Reject literal private IPs in the URL host (before DNS)
        if (IPAddress.TryParse(uri.Host, out IPAddress? literalIp) && IsBlockedIp(literalIp))
            throw new DataLookupException($"Refused: literal IP '{uri.Host}' is a private/local address.");

        return uri;
    }

    /// <summary>
    /// Resolves <paramref name="host"/> and throws <see cref="DataLookupException"/> if ANY resolved
    /// address is loopback/private/link-local/ULA/CGNAT/multicast/unspecified.
    /// </summary>
    internal static async Task<IReadOnlyList<IPAddress>> ResolveAndValidateAsync(
        string host, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new DataLookupException("Empty host.");
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            throw new DataLookupException("Refused: localhost is not allowed.");

        IPAddress[] addrs = IPAddress.TryParse(host, out IPAddress? literal)
            ? new[] { literal }
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

        if (addrs.Length == 0)
            throw new DataLookupException($"Refused: '{host}' did not resolve to any address.");
        foreach (IPAddress a in addrs)
            if (IsBlockedIp(a))
                throw new DataLookupException(
                    $"Refused: '{host}' resolves to a private/local address, which is not allowed.");
        return addrs;
    }

    /// <summary>True for loopback / RFC1918 / link-local / ULA / CGNAT / multicast / unspecified. Pure.</summary>
    internal static bool IsBlockedIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;                 // 127.0.0.0/8, ::1
        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return b[0] is 10 or 127 or 0
                || (b[0] == 172 && b[1] is >= 16 and <= 31)        // 172.16.0.0/12
                || (b[0] == 192 && b[1] == 168)                    // 192.168.0.0/16
                || (b[0] == 169 && b[1] == 254)                    // 169.254.0.0/16 (incl. 169.254.169.254 metadata)
                || (b[0] == 100 && b[1] is >= 64 and <= 127)       // 100.64.0.0/10 CGNAT
                || b[0] >= 224;                                    // 224.0.0.0/4 multicast + 240.0.0.0/4 reserved
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6Any)) return true;         // ::
            byte first = ip.GetAddressBytes()[0];
            return (first & 0xFE) == 0xFC;                         // fc00::/7 unique-local
        }
        return true; // unknown address family — fail closed
    }

    /// <summary>Connect-time SSRF pin: validates the target host, then connects to a validated IP.</summary>
    private static async ValueTask<Stream> SsrfGuardedConnectAsync(
        SocketsHttpConnectionContext context, CancellationToken ct)
    {
        DnsEndPoint ep = context.DnsEndPoint;
        IReadOnlyList<IPAddress> addrs = await ResolveAndValidateAsync(ep.Host, ct).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addrs[0], ep.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsRedirect(HttpStatusCode c) =>
        c is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
          or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static async Task<byte[]> ReadCappedAsync(
        HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int read;
        while (ms.Length < maxBytes && (read = await stream.ReadAsync(buf, ct)) > 0)
        {
            int take = (int)Math.Min(read, maxBytes - ms.Length);
            ms.Write(buf, 0, take);
        }
        return ms.ToArray();
    }

    // ── CSV → JSON helper ─────────────────────────────────────────────────────

    /// <summary>
    /// Converts a CSV string (first row = headers) into a JSON array-of-objects string.
    /// Handles quoted fields.  Returns an error JSON on parse failure.
    /// </summary>
    internal static string CsvToJson(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
            return "[]";
        try
        {
            var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2)
                return "[]";

            string[] headers = ParseCsvRow(lines[0]);
            var rows = new List<Dictionary<string, string>>(lines.Length - 1);
            for (int i = 1; i < lines.Length; i++)
            {
                string[] vals = ParseCsvRow(lines[i]);
                var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int j = 0; j < headers.Length; j++)
                    row[headers[j]] = j < vals.Length ? vals[j] : "";
                rows.Add(row);
            }
            return JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = false });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = "csv_parse_failed", detail = ex.Message });
        }
    }

    private static string[] ParseCsvRow(string line)
    {
        line = line.TrimEnd('\r');
        var fields = new List<string>();
        int i = 0;
        while (i < line.Length)
        {
            if (line[i] == '"')
            {
                var sb = new StringBuilder();
                i++; // skip opening quote
                while (i < line.Length)
                {
                    if (line[i] == '"')
                    {
                        i++;
                        if (i < line.Length && line[i] == '"') { sb.Append('"'); i++; } // escaped quote
                        else break; // end of field
                    }
                    else { sb.Append(line[i]); i++; }
                }
                fields.Add(sb.ToString());
                if (i < line.Length && line[i] == ',') i++; // skip comma
            }
            else
            {
                int comma = line.IndexOf(',', i);
                if (comma == -1)
                {
                    fields.Add(line[i..]);
                    break;
                }
                fields.Add(line[i..comma]);
                i = comma + 1;
            }
        }
        // Handle trailing comma
        if (line.EndsWith(',')) fields.Add("");
        return fields.ToArray();
    }

    private static string NormalizeJsonBody(string s)
    {
        // Validate it parses as JSON; if not, wrap it
        try
        {
            using var doc = JsonDocument.Parse(s);
            return s; // valid JSON, return as-is
        }
        catch
        {
            return JsonSerializer.Serialize(new { text = s.Length <= 4096 ? s : s[..4096] });
        }
    }

    // ── IDisposable ───────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
