using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Axon.Actions;
using Axon.Core;
using Axon.Perception;
using Axon.Reasoning;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE unit tests for the data power layer: <c>data_lookup</c> + <c>web_fetch_data</c> tools.
///
/// Coverage:
/// <list type="number">
///   <item>Tier-predicate acceptance — both tools must pass BoardHost.IsToolReadOnly criteria.</item>
///   <item>Descriptor contracts — ReadOnlyPerception tier, no confirmation, not dangerous.</item>
///   <item>Normalization — symbol aliases, FX pairs, index caret logic.</item>
///   <item>Yahoo Finance v8 JSON parse — price/change/series extraction from canned payload.</item>
///   <item>CoinGecko JSON parse — normalisation of the simple/price response.</item>
///   <item>Open-Meteo JSON parse — weather snapshot + hourly series.</item>
///   <item>CSV → JSON — header-row parsing, quoted fields, trailing comma.</item>
///   <item>SSRF guard — loopback/RFC1918/link-local/CGNAT/metadata, .local/.invalid, literal IPs.</item>
///   <item>SSRF redirect chain — blocked when ANY hop resolves to a private address.</item>
///   <item>web_fetch_data execution — JSON/CSV/text format over fake transport.</item>
///   <item>data_lookup execution over fake transport — stock/index/crypto/fx/weather.</item>
///   <item>E2E gated test (AXON_NET_E2E=1) — real network, live S&amp;P 500 price.</item>
/// </list>
/// </summary>
public sealed class DataToolsTests
{
    // ── Fake transport ────────────────────────────────────────────────────────

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        private readonly List<Uri> _requests = new();
        public IReadOnlyList<Uri> Requests => _requests;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
            => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            _requests.Add(request.RequestUri!);
            return Task.FromResult(_respond(request));
        }
    }

    private static DataLookupReader FakeReader(Func<HttpRequestMessage, HttpResponseMessage> handler)
        => new(new HttpClient(new FakeHandler(handler)));

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage CsvResponse(string csv) =>
        new(HttpStatusCode.OK) { Content = new StringContent(csv, Encoding.UTF8, "text/csv") };

    private static HttpResponseMessage TextResponse(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/plain") };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // ── 1. Tier-predicate acceptance ──────────────────────────────────────────

    /// <summary>
    /// Both tools must satisfy the BoardHost.IsToolReadOnly predicate:
    /// ReadOnlyPerception AND !RequiresConfirmation AND !IsDangerous.
    /// </summary>
    [Fact]
    public void BothTools_PassBoardHostIsReadOnlyPredicate()
    {
        using var reader = FakeReader(_ => JsonResponse("{}"));
        var tools = DataToolFactory.CreateAll(reader);

        foreach (var tool in tools)
        {
            var d = tool.Descriptor;
            // The predicate mirrors BoardHost.IsToolReadOnly exactly:
            // Both data tools are AppApi (network reads of keyless external APIs); the §12 scope verifier
            // forbids NetHosts on ReadOnlyPerception, so they must be AppApi with !RequiresConfirmation && !IsDangerous.
            Assert.Equal(ToolTier.AppApi, d.Tier);
            Assert.False(d.Scope.RequiresConfirmation, $"{d.Name}: must not require confirmation");
            Assert.False(d.Scope.IsDangerous, $"{d.Name}: must not be dangerous (no FsWrite/SpendsMoney)");
        }
    }

    // ── 2. Descriptor contracts ───────────────────────────────────────────────

    [Fact]
    public void DataLookupTool_Descriptor_IsCorrect()
    {
        using var reader = FakeReader(_ => JsonResponse("{}"));
        var tool = new DataLookupTool(reader);
        var d = tool.Descriptor;

        Assert.Equal(DataLookupTool.ToolName, d.Name);
        Assert.Equal(ToolTier.AppApi, d.Tier);
        Assert.False(d.Scope.SpendsMoney);
        Assert.False(d.Scope.IsDangerous);
        Assert.False(d.Scope.RequiresConfirmation);
        Assert.False(d.Scope.TouchesUntrustedContent);  // structured market data, not arbitrary user content
        Assert.True(d.Scope.NetHosts.Count > 0);
        // Should list the known data endpoints
        Assert.Contains("query1.finance.yahoo.com", d.Scope.NetHosts);
        Assert.Contains("api.coingecko.com", d.Scope.NetHosts);
    }

    [Fact]
    public void WebFetchDataTool_Descriptor_IsCorrect()
    {
        using var reader = FakeReader(_ => JsonResponse("{}"));
        var tool = new WebFetchDataTool(reader);
        var d = tool.Descriptor;

        Assert.Equal(WebFetchDataTool.ToolName, d.Name);
        Assert.Equal(ToolTier.AppApi, d.Tier);
        Assert.False(d.Scope.SpendsMoney);
        Assert.False(d.Scope.IsDangerous);
        Assert.False(d.Scope.RequiresConfirmation);
        Assert.True(d.Scope.TouchesUntrustedContent); // external content — marked untrusted
        // Wildcard host scope for arbitrary public URLs
        Assert.Contains("*", d.Scope.NetHosts);
    }

    [Fact]
    public void DataToolFactory_CreatesExactlyThreeTools_InStableOrder()
    {
        using var reader = FakeReader(_ => JsonResponse("{}"));
        var tools = DataToolFactory.CreateAll(reader);

        Assert.Equal(3, tools.Count);
        Assert.Equal(DataLookupTool.ToolName, tools[0].Descriptor.Name);
        Assert.Equal(WebFetchDataTool.ToolName, tools[1].Descriptor.Name);
        Assert.Equal(NewsLookupTool.ToolName, tools[2].Descriptor.Name);
    }

    // ── 3. Symbol normalisation ───────────────────────────────────────────────

    [Theory]
    [InlineData("SPX",      "^GSPC")]
    [InlineData("sp500",    "^GSPC")]
    [InlineData("S&P500",   "^GSPC")]
    [InlineData("ndx",      "^IXIC")]
    [InlineData("NASDAQ",   "^IXIC")]
    [InlineData("DJI",      "^DJI")]
    [InlineData("DOW",      "^DJI")]
    [InlineData("FTSE",     "^FTSE")]
    [InlineData("DAX",      "^GDAXI")]
    [InlineData("NIKKEI",   "^N225")]
    [InlineData("VIX",      "^VIX")]
    [InlineData("GSPC",     "^GSPC")]
    [InlineData("CUSTOM",   "^CUSTOM")]   // unknown → prepend caret
    public void NormalizeIndexSymbol_MapsCorrectly(string input, string expected)
        => Assert.Equal(expected, DataLookupReader.NormalizeIndexSymbol(input));

    [Theory]
    [InlineData("EURUSD",   "EURUSD=X")]
    [InlineData("eur/usd",  "EURUSD=X")]
    [InlineData("GBP-USD",  "GBPUSD=X")]
    [InlineData("USDJPY=X", "USDJPY=X")]  // already correct — passthrough
    public void NormalizeFxSymbol_MapsCorrectly(string input, string expected)
        => Assert.Equal(expected, DataLookupReader.NormalizeFxSymbol(input));

    [Theory]
    [InlineData("aapl",  "AAPL")]
    [InlineData("MSFT",  "MSFT")]
    public void NormalizeStockSymbol_Uppercases(string input, string expected)
        => Assert.Equal(expected, DataLookupReader.NormalizeStockSymbol(input));

    // ── 4. Yahoo Finance v8 JSON parse ────────────────────────────────────────

    private const string YahooSpxSample = """
        {
          "chart": {
            "result": [{
              "meta": {
                "currency": "USD",
                "symbol": "^GSPC",
                "longName": "S&P 500",
                "regularMarketPrice": 5432.10,
                "chartPreviousClose": 5400.00,
                "regularMarketTime": 1700000000
              },
              "timestamp": [1700001000, 1700001300, 1700001600],
              "indicators": {
                "quote": [{
                  "open":  [5410.0, 5420.0, 5430.0],
                  "high":  [5415.0, 5425.0, 5435.0],
                  "low":   [5405.0, 5415.0, 5425.0],
                  "close": [5412.0, 5422.0, 5432.0],
                  "volume":[null,   null,   null]
                }]
              }
            }],
            "error": null
          }
        }
        """;

    [Fact]
    public void ParseYahooChart_ExtractsPrice_Change_Name()
    {
        var result = DataLookupReader.ParseYahooChart(YahooSpxSample, "^GSPC", "index", series: false);

        Assert.Equal("index", result.Kind);
        Assert.Equal("^GSPC", result.Symbol);
        Assert.Equal("S&P 500", result.Name);
        Assert.Equal(5432.10, result.Price!.Value, precision: 2);
        Assert.Equal(5432.10 - 5400.00, result.Change!.Value, precision: 2);
        Assert.Equal("USD", result.CurrencyOrUnit);
        Assert.Null(result.Series);  // series=false
    }

    [Fact]
    public void ParseYahooChart_Series_True_FillsPoints()
    {
        var result = DataLookupReader.ParseYahooChart(YahooSpxSample, "^GSPC", "index", series: true);

        Assert.NotNull(result.Series);
        Assert.Equal(3, result.Series!.Count);
        Assert.Equal(1700001000L, result.Series[0].T);
        Assert.Equal(5410.0, result.Series[0].O!.Value, precision: 2);
        Assert.Equal(5432.0, result.Series[2].C!.Value, precision: 2);
    }

    [Fact]
    public void ParseYahooChart_NullCloseBar_IsSkipped()
    {
        const string json = """
            {
              "chart": {
                "result": [{
                  "meta": {
                    "currency":"USD","symbol":"AAPL","regularMarketPrice":200.0,
                    "chartPreviousClose":198.0,"regularMarketTime":1700000000
                  },
                  "timestamp": [1,2,3],
                  "indicators": { "quote": [{ "open":[1,null,3],"high":[1,null,3],"low":[1,null,3],"close":[1,null,3] }] }
                }],
                "error": null
              }
            }
            """;
        var result = DataLookupReader.ParseYahooChart(json, "AAPL", "stock", series: true);
        // Null-close bar at index 1 should be skipped
        Assert.Equal(2, result.Series!.Count);
    }

    [Fact]
    public void ParseYahooChart_ErrorField_ThrowsDataLookupException()
    {
        const string json = """
            {
              "chart": {
                "result": null,
                "error": { "code": "Not Found", "description": "No fundamentals data found" }
              }
            }
            """;
        var ex = Assert.Throws<DataLookupException>(() =>
            DataLookupReader.ParseYahooChart(json, "FAKE", "stock", false));
        Assert.Contains("No fundamentals", ex.Message);
    }

    [Fact]
    public void ParseYahooChart_EmptyResult_ThrowsDataLookupException()
    {
        const string json = """{"chart":{"result":[],"error":null}}""";
        Assert.Throws<DataLookupException>(() =>
            DataLookupReader.ParseYahooChart(json, "FAKE", "stock", false));
    }

    // ── 5. CoinGecko parse ────────────────────────────────────────────────────

    [Fact]
    public void ParseCoinGecko_ExtractsPriceAndChange()
    {
        const string json = """
            {"bitcoin":{"usd":61500.0,"usd_24h_change":-2.5}}
            """;
        var result = DataLookupReader.ParseCoinGecko(json, "bitcoin");

        Assert.Equal("crypto", result.Kind);
        Assert.Equal("bitcoin", result.Symbol);
        Assert.Equal(61500.0, result.Price!.Value, precision: 2);
        Assert.Equal(-2.5, result.ChangePct!.Value, precision: 3);
        Assert.Equal("USD", result.CurrencyOrUnit);
        // change = price * changePct/100
        Assert.Equal(61500.0 * -2.5 / 100, result.Change!.Value, precision: 2);
    }

    [Fact]
    public void ParseCoinGecko_EmptyObject_ThrowsDataLookupException()
    {
        Assert.Throws<DataLookupException>(() =>
            DataLookupReader.ParseCoinGecko("{}", "xyz"));
    }

    // ── 6. Open-Meteo parse ───────────────────────────────────────────────────

    private const string OpenMeteoSample = """
        {
          "current_weather": {
            "temperature": 18.5,
            "windspeed": 12.3,
            "weathercode": 3,
            "time": "2026-06-10T10:00"
          },
          "hourly": {
            "time": ["2026-06-10T00:00","2026-06-10T01:00","2026-06-10T02:00"],
            "temperature_2m": [15.0, 15.5, 16.0]
          }
        }
        """;

    [Fact]
    public void ParseOpenMeteo_ExtractsTemperatureAndWind()
    {
        var result = DataLookupReader.ParseOpenMeteo(OpenMeteoSample, "London", "London, GB", series: false);

        Assert.Equal("weather", result.Kind);
        Assert.Equal("London", result.Symbol);
        Assert.Equal(18.5, result.Price!.Value, precision: 2);
        Assert.Equal("°C", result.CurrencyOrUnit);
        Assert.Contains("Overcast", result.Name); // code 3 = Overcast
        Assert.Null(result.Series);
    }

    [Fact]
    public void ParseOpenMeteo_Series_True_FillsHourlyPoints()
    {
        var result = DataLookupReader.ParseOpenMeteo(OpenMeteoSample, "London", "London, GB", series: true);

        Assert.NotNull(result.Series);
        Assert.Equal(3, result.Series!.Count);
        Assert.Equal(15.0, result.Series[0].V!.Value, precision: 2);
        Assert.Equal(16.0, result.Series[2].V!.Value, precision: 2);
    }

    [Fact]
    public void ParseOpenMeteo_MissingCurrentWeather_ThrowsDataLookupException()
    {
        Assert.Throws<DataLookupException>(() =>
            DataLookupReader.ParseOpenMeteo("{}", "X", "X", false));
    }

    private const string OpenMeteoDailySample = """
        {
          "current_weather": { "temperature": 18.5, "windspeed": 12.3, "weathercode": 0, "time": "2026-06-29T10:00" },
          "daily": {
            "time": ["2026-06-29","2026-06-30","2026-07-01"],
            "temperature_2m_max": [24.1, 25.6, 22.0],
            "temperature_2m_min": [14.3, 15.0, 13.8],
            "weathercode": [0, 61, 3]
          }
        }
        """;

    [Fact]
    public void ParseOpenMeteo_Daily_FillsSevenDayForecast()
    {
        var result = DataLookupReader.ParseOpenMeteo(OpenMeteoDailySample, "London", "London, GB", series: false);

        Assert.NotNull(result.Daily);
        Assert.Equal(3, result.Daily!.Count);
        Assert.Equal(24.1, result.Daily[0].Max, precision: 1);
        Assert.Equal(14.3, result.Daily[0].Min, precision: 1);
        Assert.Equal("Clear sky", result.Daily[0].Cond);   // code 0
        Assert.Equal("Rain", result.Daily[1].Cond);        // code 61
        Assert.Contains("Jun", result.Daily[0].Date);      // formatted "ddd d MMM"
    }

    [Fact]
    public void ParseOpenMeteo_NoDailyBlock_LeavesDailyNull()
    {
        var result = DataLookupReader.ParseOpenMeteo(OpenMeteoSample, "London", "London, GB", series: false);
        Assert.Null(result.Daily);
    }

    // ── 7. CSV → JSON ─────────────────────────────────────────────────────────

    [Fact]
    public void CsvToJson_SimpleRows_ConvertsToArrayOfObjects()
    {
        const string csv = "Symbol,Close,Volume\nAAPL,200.5,12345\nMSFT,310.0,6789\n";
        string json = DataLookupReader.CsvToJson(csv);

        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement;
        Assert.Equal(JsonValueKind.Array, arr.ValueKind);
        Assert.Equal(2, arr.GetArrayLength());
        Assert.Equal("AAPL", arr[0].GetProperty("Symbol").GetString());
        Assert.Equal("200.5", arr[0].GetProperty("Close").GetString());
        Assert.Equal("MSFT", arr[1].GetProperty("Symbol").GetString());
    }

    [Fact]
    public void CsvToJson_QuotedFields_HandledCorrectly()
    {
        const string csv = "Name,Value\n\"Smith, John\",42\n\"He said \"\"hi\"\"\",99\n";
        string json = DataLookupReader.CsvToJson(csv);

        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement;
        Assert.Equal(2, arr.GetArrayLength());
        Assert.Equal("Smith, John", arr[0].GetProperty("Name").GetString());
        Assert.Equal("He said \"hi\"", arr[1].GetProperty("Name").GetString());
    }

    [Fact]
    public void CsvToJson_EmptyInput_ReturnsEmptyArray()
    {
        Assert.Equal("[]", DataLookupReader.CsvToJson(""));
        Assert.Equal("[]", DataLookupReader.CsvToJson("   "));
    }

    [Fact]
    public void CsvToJson_OnlyHeader_ReturnsEmptyArray()
    {
        Assert.Equal("[]", DataLookupReader.CsvToJson("A,B,C\n"));
    }

    // ── 8. SSRF guard — IsBlockedIp ───────────────────────────────────────────

    [Theory]
    // Loopback
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.255")]
    // RFC1918
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.0.1")]
    [InlineData("192.168.255.255")]
    // Link-local
    [InlineData("169.254.0.1")]
    [InlineData("169.254.169.254")]  // cloud metadata endpoint
    // CGNAT
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.255")]
    // Multicast / reserved
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    // Unspecified
    [InlineData("0.0.0.0")]
    // IPv6 loopback
    [InlineData("::1")]
    // IPv6 unique-local
    [InlineData("fc00::1")]
    [InlineData("fd00::1")]
    // IPv6 link-local
    [InlineData("fe80::1")]
    public void IsBlockedIp_BlocksPrivateAndReservedRanges(string ip)
        => Assert.True(DataLookupReader.IsBlockedIp(IPAddress.Parse(ip)),
            $"Expected {ip} to be blocked");

    [Theory]
    [InlineData("8.8.8.8")]           // public Google DNS
    [InlineData("1.1.1.1")]           // Cloudflare
    [InlineData("93.184.216.34")]     // example.com
    [InlineData("172.15.0.1")]        // just BELOW 172.16/12
    [InlineData("172.32.0.1")]        // just ABOVE 172.31/12
    [InlineData("100.63.255.255")]    // just BELOW CGNAT 100.64/10
    [InlineData("100.128.0.1")]       // just ABOVE CGNAT
    [InlineData("2606:4700:4700::1111")] // Cloudflare public IPv6
    public void IsBlockedIp_AllowsPublicAddresses(string ip)
        => Assert.False(DataLookupReader.IsBlockedIp(IPAddress.Parse(ip)),
            $"Expected {ip} to be allowed");

    // ── 9. SSRF guard — ParseHttpUrl ─────────────────────────────────────────

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://ftp.example.com/x")]
    [InlineData("data:text/plain,hello")]
    [InlineData("not a url")]
    [InlineData("")]
    [InlineData("/relative/path")]
    public void ParseHttpUrl_RejectsBadSchemeOrMalformed(string url)
        => Assert.Throws<DataLookupException>(() => DataLookupReader.ParseHttpUrl(url));

    [Theory]
    [InlineData("http://localhost/x")]
    [InlineData("https://localhost/x")]
    public void ParseHttpUrl_RejectsLocalhost(string url)
        => Assert.Throws<DataLookupException>(() => DataLookupReader.ParseHttpUrl(url));

    [Theory]
    [InlineData("http://someservice.local/api")]
    [InlineData("https://internal.internal/data")]
    [InlineData("https://test.invalid/x")]
    public void ParseHttpUrl_RejectsInternalTLDs(string url)
        => Assert.Throws<DataLookupException>(() => DataLookupReader.ParseHttpUrl(url));

    [Theory]
    [InlineData("http://10.0.0.1/secret")]
    [InlineData("http://192.168.1.1:8080/admin")]
    [InlineData("https://172.16.0.1/internal")]
    [InlineData("https://127.0.0.1/config")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]  // cloud metadata
    public void ParseHttpUrl_RejectsLiteralPrivateIPs(string url)
        => Assert.Throws<DataLookupException>(() => DataLookupReader.ParseHttpUrl(url));

    [Theory]
    [InlineData("https://api.coingecko.com/api/v3/simple/price")]
    [InlineData("http://example.com/data.json")]
    public void ParseHttpUrl_AllowsPublicHttpUrls(string url)
    {
        var uri = DataLookupReader.ParseHttpUrl(url); // should not throw
        Assert.NotNull(uri);
    }

    // ── 10. web_fetch_data over fake transport ────────────────────────────────

    [Fact]
    public async Task WebFetchData_Json_ParsesCorrectly()
    {
        const string payload = """{"price":5432.10,"symbol":"^GSPC"}""";
        using var reader = FakeReader(_ => JsonResponse(payload));
        var tool = new WebFetchDataTool(reader);

        var result = await tool.ExecuteAsync("id1", Json("""
            {"url":"https://example.com/data.json","format":"json"}
            """));

        Assert.False(result.IsError);
        Assert.True(result.ContentIsUntrusted); // external content → untrusted
        // Should contain the price
        Assert.Contains("5432.10", result.Content);
    }

    [Fact]
    public async Task WebFetchData_Csv_ConvertsToJsonArray()
    {
        const string csv = "Symbol,Price\nAAPL,200.5\nMSFT,310.0\n";
        using var reader = FakeReader(_ => CsvResponse(csv));
        var tool = new WebFetchDataTool(reader);

        var result = await tool.ExecuteAsync("id2", Json("""
            {"url":"https://example.com/data.csv","format":"csv"}
            """));

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Content);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task WebFetchData_Text_ReturnsCappedText()
    {
        const string text = "hello world data";
        using var reader = FakeReader(_ => TextResponse(text));
        var tool = new WebFetchDataTool(reader);

        var result = await tool.ExecuteAsync("id3", Json("""
            {"url":"https://example.com/info.txt","format":"text"}
            """));

        Assert.False(result.IsError);
        Assert.Contains("hello world", result.Content);
    }

    [Fact]
    public async Task WebFetchData_MissingUrl_IsError()
    {
        using var reader = FakeReader(_ => JsonResponse("{}"));
        var tool = new WebFetchDataTool(reader);

        var result = await tool.ExecuteAsync("id4", Json("{}"));

        Assert.True(result.IsError);
        Assert.Contains("url", result.Content.ToLowerInvariant());
    }

    [Fact]
    public async Task WebFetchData_PrivateIpUrl_IsError_NotUntrusted()
    {
        using var reader = FakeReader(_ => JsonResponse("{}"));
        var tool = new WebFetchDataTool(reader);

        var result = await tool.ExecuteAsync("id5", Json("""
            {"url":"http://192.168.1.1/api","format":"json"}
            """));

        // SSRF: should be a clean error, not untrusted content with the IP's data
        Assert.True(result.IsError);
        Assert.False(result.ContentIsUntrusted);
    }

    // ── 11. data_lookup execution over fake transport ─────────────────────────

    [Fact]
    public async Task DataLookup_Stock_ReturnsNormalisedJson()
    {
        const string yahooJson = """
            {
              "chart": { "result": [{
                "meta": { "currency":"USD","symbol":"AAPL","longName":"Apple Inc.",
                          "regularMarketPrice":200.0,"chartPreviousClose":195.0,
                          "regularMarketTime":1700000000 },
                "timestamp": [1700001000],
                "indicators": { "quote": [{"open":[199.0],"high":[201.0],"low":[198.0],"close":[200.0]}] }
              }], "error": null }
            }
            """;

        using var reader = FakeReader(_ => JsonResponse(yahooJson));
        var tool = new DataLookupTool(reader);

        var result = await tool.ExecuteAsync("id6", Json("""
            {"kind":"stock","symbol":"AAPL","series":true}
            """));

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Content);
        var root = doc.RootElement;
        Assert.Equal("stock", root.GetProperty("kind").GetString());
        Assert.Equal("AAPL", root.GetProperty("symbol").GetString());
        Assert.Equal(200.0, root.GetProperty("price").GetDouble(), precision: 2);
        Assert.Equal(5.0, root.GetProperty("change").GetDouble(), precision: 2);
        // series present since series=true
        Assert.Equal(JsonValueKind.Array, root.GetProperty("series").ValueKind);
    }

    [Fact]
    public async Task DataLookup_MissingKind_IsError()
    {
        using var reader = FakeReader(_ => JsonResponse("{}"));
        var tool = new DataLookupTool(reader);

        var result = await tool.ExecuteAsync("id7", Json("""{"symbol":"AAPL"}"""));

        Assert.True(result.IsError);
        Assert.Contains("kind", result.Content.ToLowerInvariant());
    }

    [Fact]
    public async Task DataLookup_MissingSymbol_IsError()
    {
        using var reader = FakeReader(_ => JsonResponse("{}"));
        var tool = new DataLookupTool(reader);

        var result = await tool.ExecuteAsync("id8", Json("""{"kind":"stock"}"""));

        Assert.True(result.IsError);
        Assert.Contains("symbol", result.Content.ToLowerInvariant());
    }

    [Fact]
    public async Task DataLookup_UnknownKind_ReturnsErrorJson()
    {
        using var reader = FakeReader(_ => JsonResponse("{}"));
        var tool = new DataLookupTool(reader);

        var result = await tool.ExecuteAsync("id9", Json("""{"kind":"magic","symbol":"X"}"""));

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Content);
        Assert.True(doc.RootElement.TryGetProperty("error", out _),
            "Unknown kind should return {error:...} JSON, not a tool error");
    }

    [Fact]
    public async Task DataLookup_Crypto_FallsBackToCoinGecko_WhenYahooFails()
    {
        // First request (Yahoo) → 500 error; second request (CoinGecko) → success
        int callCount = 0;
        using var reader = FakeReader(req =>
        {
            callCount++;
            if (callCount == 1)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            // CoinGecko response
            return JsonResponse("""{"bitcoin":{"usd":65000.0,"usd_24h_change":1.5}}""");
        });
        var tool = new DataLookupTool(reader);

        var result = await tool.ExecuteAsync("id10", Json("""{"kind":"crypto","symbol":"bitcoin"}"""));

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Content);
        var root = doc.RootElement;
        Assert.Equal("crypto", root.GetProperty("kind").GetString());
        Assert.Equal(65000.0, root.GetProperty("price").GetDouble(), precision: 1);
    }

    [Fact]
    public async Task DataLookup_Weather_ReturnsTempAndUnit()
    {
        // Geocode call → location found; forecast call → weather data
        int calls = 0;
        using var reader = FakeReader(req =>
        {
            calls++;
            if (calls == 1)
            {
                // Geocoding response
                return JsonResponse("""
                    {"results":[{"name":"London","latitude":51.5,"longitude":-0.1,"country_code":"GB"}]}
                    """);
            }
            // Forecast response
            return JsonResponse("""
                {
                  "current_weather": {
                    "temperature": 18.5, "windspeed": 12.0, "weathercode": 1, "time":"2026-06-10T12:00"
                  },
                  "hourly": { "time": ["2026-06-10T00:00"], "temperature_2m":[15.0] }
                }
                """);
        });
        var tool = new DataLookupTool(reader);

        var result = await tool.ExecuteAsync("id11", Json("""{"kind":"weather","symbol":"London"}"""));

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Content);
        var root = doc.RootElement;
        Assert.Equal("weather", root.GetProperty("kind").GetString());
        Assert.Equal(18.5, root.GetProperty("price").GetDouble(), precision: 2);
        Assert.Equal("°C", root.GetProperty("currencyOrUnit").GetString());
    }

    // ── 12. E2E gated test (AXON_NET_E2E=1) ──────────────────────────────────

    /// <summary>
    /// Real-network E2E test: fetch the live S&amp;P 500 price via Yahoo Finance.
    /// Only runs when env AXON_NET_E2E=1. Asserts that a numeric price &gt; 0 is returned.
    /// Reports the actual price in the assertion message for the probe log.
    /// </summary>
    [Fact]
    public async Task E2E_DataLookup_Index_SPX_ReturnsLiveNumericPrice()
    {
        if (Environment.GetEnvironmentVariable("AXON_NET_E2E") != "1")
            return; // skip unless explicitly enabled

        using var reader = new DataLookupReader();
        DataLookupResult result = await reader.LookupAsync("index", "SPX", series: true);

        Assert.Equal("index", result.Kind);
        Assert.NotNull(result.Price);
        Assert.True(result.Price > 0, $"Expected positive S&P price; got {result.Price}");
        Assert.NotNull(result.Series);
        Assert.True(result.Series!.Count > 0, "Expected at least one intraday bar");

        // Log the live value so the test output shows it
        var output = new System.Text.StringBuilder();
        output.AppendLine($"[E2E] S&P 500 live price: {result.Price:F2}");
        output.AppendLine($"[E2E] Name: {result.Name}");
        output.AppendLine($"[E2E] Change: {result.Change:+0.00;-0.00} ({result.ChangePct:+0.00;-0.00}%)");
        output.AppendLine($"[E2E] Series bars: {result.Series.Count}, last close: {result.Series[^1].C}");
        output.AppendLine($"[E2E] Updated: {result.Updated}");
        // xUnit captures Console.WriteLine in test output
        Console.WriteLine(output.ToString());
    }
    // ── 13. §12 scope verifier: both data tools must pass EnsureScopeConsistent ──────────────────

    /// <summary>
    /// Both data tools are tier AppApi and declare NetHosts — the §12 scope verifier (CapabilityEnforcer)
    /// must NOT throw ScopeViolationException for them. (ReadOnlyPerception + NetHosts would throw, which
    /// was the bug; AppApi + NetHosts is the correct, permitted combination.)
    /// </summary>
    [Fact]
    public void BothTools_PassSection12ScopeVerifier_EnsureScopeConsistent()
    {
        using var reader = FakeReader(_ => JsonResponse("{}"));
        var tools = DataToolFactory.CreateAll(reader);
        var enforcer = new Axon.Safety.CapabilityEnforcer();

        foreach (var tool in tools)
        {
            // Must not throw — AppApi tier is permitted to hold NetHosts scope.
            var ex = Record.Exception(() => enforcer.EnsureScopeConsistent(tool.Descriptor));
            Assert.Null(ex);
        }
    }

    /// <summary>
    /// Both data tools must satisfy the BoardHost.IsToolReadOnly predicate via a real BoardHost
    /// backed by a real StubRegistry, confirming the AppApi-tier extension works end-to-end.
    /// </summary>
    [Fact]
    public void BothTools_PassBoardHostIsToolReadOnly_ViaRealBoardHost()
    {
        using var reader = FakeReader(_ => JsonResponse("{}"));
        var tools = DataToolFactory.CreateAll(reader);

        // Build a minimal stub registry + BoardHost (mirrors BoardHostTests pattern).
        var reg = new StubRegistry();
        foreach (var t in tools)
            reg.Add(t);

        var host = new BoardHost(
            reg,
            (_, _, _) => Task.FromResult(new Axon.Reasoning.GatedToolResult("{}", false, false)));

        foreach (var tool in tools)
            Assert.True(host.IsToolReadOnly(tool.Descriptor.Name),
                $"{tool.Descriptor.Name} should be read-only for board auto-refresh");
    }

    // ── Helper stubs (mirrors BoardHostTests) ────────────────────────────────────────────────────

    private sealed class StubRegistry : IToolRegistry
    {
        private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);
        private readonly List<ToolDescriptor> _ordered = new();

        public void Add(ITool tool)
        {
            _tools[tool.Descriptor.Name] = tool;
            _ordered.Add(tool.Descriptor);
        }

        public IReadOnlyList<ToolDescriptor> Descriptors => _ordered;
        public bool TryGet(string name, out ITool tool) => _tools.TryGetValue(name, out tool!);
        public void Register(ITool tool) => Add(tool);
        public void Replace(ITool tool) { }
        public void Remove(string name) { }
    }
}
