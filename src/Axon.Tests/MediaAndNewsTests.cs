using System.Linq;
using System.Text.Json;
using Axon;
using Axon.Actions;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE tests for Phase 1 viewer media + news: BoardSpec validation of the new video/embed/audio
/// component types, the keyless news parsers (GDELT + Google News RSS), the server-side NewsBoard
/// spec builder, and the curated live-stream MediaCatalog.
/// </summary>
public sealed class MediaAndNewsTests
{
    // ── BoardSpec: media component validation ──────────────────────────────────

    [Fact]
    public void Video_Https_Src_Is_Valid()
    {
        var r = BoardSpec.Validate("""
            {"v":2,"title":"V","body":[{"t":"video","src":"https://cdn.example.com/live.m3u8","span":8,"rows":3}]}
            """);
        Assert.True(r.Ok, string.Join("; ", r.Errors));
    }

    [Fact]
    public void Video_Binding_Src_Is_Valid()
    {
        var r = BoardSpec.Validate("""
            {"v":2,"title":"V","sources":{"news":{"tool":"news_lookup"}},
             "body":[{"t":"video","src":"$.news.stream.hls"}]}
            """);
        Assert.True(r.Ok, string.Join("; ", r.Errors));
    }

    [Fact]
    public void Video_Http_Src_Is_Rejected()
    {
        var r = BoardSpec.Validate("""
            {"v":2,"title":"V","body":[{"t":"video","src":"http://insecure.example.com/x.mp4"}]}
            """);
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains("https"));
    }

    [Fact]
    public void Video_Missing_Src_Is_Rejected()
    {
        var r = BoardSpec.Validate("""{"v":2,"title":"V","body":[{"t":"video"}]}""");
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains(".src is required"));
    }

    [Fact]
    public void Embed_Youtube_Id_Is_Valid()
    {
        var r = BoardSpec.Validate("""
            {"v":2,"title":"E","body":[{"t":"embed","provider":"youtube","id":"dQw4w9WgXcQ"}]}
            """);
        Assert.True(r.Ok, string.Join("; ", r.Errors));
    }

    [Fact]
    public void Embed_Missing_Id_Is_Rejected()
    {
        var r = BoardSpec.Validate("""{"v":2,"title":"E","body":[{"t":"embed","provider":"youtube"}]}""");
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains(".id is required"));
    }

    [Fact]
    public void Embed_Bad_Id_Is_Rejected()
    {
        var r = BoardSpec.Validate("""{"v":2,"title":"E","body":[{"t":"embed","id":"\"><script>"}]}""");
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains("not a valid id"));
    }

    [Fact]
    public void Embed_Unknown_Provider_Is_Rejected()
    {
        var r = BoardSpec.Validate("""{"v":2,"title":"E","body":[{"t":"embed","provider":"vimeo","id":"123456"}]}""");
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains("not allowed"));
    }

    [Fact]
    public void Audio_Https_Src_Is_Valid()
    {
        var r = BoardSpec.Validate("""
            {"v":2,"title":"A","body":[{"t":"audio","src":"https://radio.example.com/stream.m3u8","title":"Radio"}]}
            """);
        Assert.True(r.Ok, string.Join("; ", r.Errors));
    }

    // ── DataLookupReader: GDELT parser ─────────────────────────────────────────

    [Fact]
    public void ParseGdelt_Extracts_Items_Https_Image_Only()
    {
        const string json = """
            {"articles":[
              {"url":"https://apnews.com/a","title":"Headline One","domain":"apnews.com",
               "socialimage":"https://apnews.com/img.jpg","seendate":"20260628T153000Z"},
              {"url":"https://bbc.com/b","title":"Headline Two","domain":"bbc.com",
               "socialimage":"http://bbc.com/insecure.jpg","seendate":"20260628T160000Z"},
              {"url":"","title":"No url dropped","domain":"x.com"}
            ]}
            """;
        var items = DataLookupReader.ParseGdelt(json);

        Assert.Equal(2, items.Count); // third dropped (empty url)
        Assert.Equal("Headline One", items[0].Title);
        Assert.Equal("https://apnews.com/a", items[0].Url);
        Assert.Equal("apnews.com", items[0].Source);
        Assert.Equal("https://apnews.com/img.jpg", items[0].Image);
        Assert.Contains("2026-06-28T15:30:00", items[0].Published);
        Assert.Null(items[1].Image); // http image dropped (https-only)
    }

    [Fact]
    public void ParseGdelt_Empty_Or_Malformed_Returns_Empty()
    {
        Assert.Empty(DataLookupReader.ParseGdelt("""{"articles":[]}"""));
        Assert.Empty(DataLookupReader.ParseGdelt("""{"notArticles":1}"""));
    }

    // ── DataLookupReader: Google News RSS parser ───────────────────────────────

    [Fact]
    public void ParseGoogleNewsRss_Extracts_Items()
    {
        const string xml = """
            <?xml version="1.0"?>
            <rss version="2.0"><channel>
              <item><title>RSS Headline</title><link>https://news.example.com/x</link>
                <pubDate>Sun, 28 Jun 2026 15:30:00 GMT</pubDate><source url="https://ap.org">AP</source></item>
              <item><title>Second Story</title><link>https://news.example.com/y</link></item>
            </channel></rss>
            """;
        var items = DataLookupReader.ParseGoogleNewsRss(xml);

        Assert.Equal(2, items.Count);
        Assert.Equal("RSS Headline", items[0].Title);
        Assert.Equal("https://news.example.com/x", items[0].Url);
        Assert.Equal("AP", items[0].Source);
        Assert.Contains("2026-06-28T15:30:00", items[0].Published);
        Assert.Null(items[0].Image); // RSS has no images
        Assert.Equal("Second Story", items[1].Title);
    }

    [Fact]
    public void ParseGoogleNewsRss_Malformed_Returns_Empty()
    {
        Assert.Empty(DataLookupReader.ParseGoogleNewsRss("not xml at all <<<"));
    }

    [Fact]
    public void Date_Parsers_Normalise_To_Iso_Utc()
    {
        Assert.Contains("2026-06-28T15:30:00", DataLookupReader.ParseGdeltDate("20260628T153000Z"));
        Assert.Equal("", DataLookupReader.ParseGdeltDate("garbage"));
        Assert.Contains("2026-06-28T15:30:00", DataLookupReader.ParseRssDate("Sun, 28 Jun 2026 15:30:00 GMT"));
        Assert.Equal("", DataLookupReader.ParseRssDate("nope"));
    }

    // ── NewsBoard spec builder ─────────────────────────────────────────────────

    [Fact]
    public void NewsBoard_Build_Is_A_Valid_Spec_With_Bindings()
    {
        var stream = new NewsStream("Test Live", "https://cdn.example.com/live.m3u8", "", "world");
        string specJson = NewsBoard.Build("world", stream, keepLive: false);

        Assert.True(BoardSpec.Validate(specJson).Ok, string.Join("; ", BoardSpec.Validate(specJson).Errors));

        using var doc = JsonDocument.Parse(specJson);
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("v").GetInt32());
        Assert.Equal("board", root.GetProperty("mode").GetString());
        Assert.Equal("news_lookup", root.GetProperty("sources").GetProperty("news").GetProperty("tool").GetString());
        Assert.Equal(180, root.GetProperty("refresh").GetProperty("intervalSec").GetInt32());

        var body = root.GetProperty("body");
        Assert.Equal("video", body[0].GetProperty("t").GetString());
        // Video sources are LITERAL (decoupled from news_lookup) so the video always plays; emitted as a
        // sources[] fallback chain, with the given stream first.
        var vsrcs = body[0].GetProperty("sources");
        Assert.Equal(JsonValueKind.Array, vsrcs.ValueKind);
        Assert.Equal("https://cdn.example.com/live.m3u8", vsrcs[0].GetString());
        Assert.Equal("section", body[1].GetProperty("t").GetString());
        Assert.Equal("$.news.items", body[1].GetProperty("body")[0].GetProperty("items").GetString());
    }

    [Fact]
    public void NewsBoard_KeepLive_Is_Widget_Mode()
    {
        var stream = new NewsStream("Test", "https://cdn.example.com/live.m3u8", "", "world");
        string specJson = NewsBoard.Build("world", stream, keepLive: true);
        using var doc = JsonDocument.Parse(specJson);
        Assert.Equal("widget", doc.RootElement.GetProperty("mode").GetString());
        Assert.True(BoardSpec.Validate(specJson).Ok);
    }

    // ── MediaCatalog ───────────────────────────────────────────────────────────

    [Fact]
    public void MediaCatalog_Streams_Are_Https_And_Unique()
    {
        var streams = MediaCatalog.NewsStreams;
        Assert.NotEmpty(streams);
        Assert.All(streams, s => Assert.StartsWith("https://", s.Hls));
        Assert.Equal(streams.Count, streams.Select(s => s.Hls).Distinct().Count());
    }

    [Fact]
    public void MediaCatalog_PickByTopic_Routes()
    {
        Assert.Equal("world", MediaCatalog.PickByTopic("world")!.Topic);
        Assert.Equal("asia", MediaCatalog.PickByTopic("asia")!.Topic);              // tag route
        Assert.Equal(MediaCatalog.NewsStreams[0], MediaCatalog.PickByTopic(null));   // default = first (world)
        Assert.Equal(MediaCatalog.NewsStreams[0], MediaCatalog.PickByTopic("technology")); // unmatched → default
    }

    [Fact]
    public void MediaCatalog_SourcesByTopic_Is_Ordered_Https_Fallback_Chain()
    {
        var srcs = MediaCatalog.SourcesByTopic("world");
        Assert.NotEmpty(srcs);
        Assert.Equal(MediaCatalog.PickByTopic("world")!.Hls, srcs[0]);                 // primary first
        Assert.All(srcs, u => Assert.StartsWith("https://", u));                       // all-https (no mixed content)
        Assert.Equal(srcs.Count, srcs.Distinct().Count());                            // de-duplicated
        Assert.Equal(MediaCatalog.NewsStreams.Count, srcs.Count);                     // every verified stream present
    }

    // ── End-to-end render (no LLM) ─────────────────────────────────────────────

    [Fact]
    public void NewsBoard_Renders_Full_Document_With_Hls_And_Video()
    {
        var stream = MediaCatalog.PickByTopic("world")!;
        string html = CanvasTemplateSpec.BuildSpec(
            "World News — Live", NewsBoard.Build("world", stream, keepLive: false), "board");

        Assert.Contains("hls.min.js", html);         // HLS engine loaded (board mode)
        Assert.Contains("id=\"ax-spec\"", html);     // spec payload inlined for the renderer
        Assert.Contains(stream.Hls, html);           // literal live-stream URL is in the video component
    }

    /// <summary>
    /// Dev helper (gated by AXON_DUMP_NEWS_HTML=1): writes the live news board document to
    /// %TEMP%\axon-news-smoke.html so it can be opened in a browser to eyeball the real video +
    /// layout (the hls.js virtual-host src falls back to the jsdelivr CDN outside the app). No-op in CI.
    /// </summary>
    [Fact]
    public void RecipeBoards_Are_Valid_Specs()
    {
        var m = BoardSpec.Validate(MarketBoard.Build("stock", "AAPL"));
        Assert.True(m.Ok, string.Join("; ", m.Errors));
        Assert.True(BoardSpec.Validate(MarketBoard.Build("crypto", "bitcoin")).Ok);
        Assert.True(BoardSpec.Validate(MarketBoard.Build("index", "^GSPC")).Ok);
        var w = BoardSpec.Validate(WeatherBoard.Build("London"));
        Assert.True(w.Ok, string.Join("; ", w.Errors));
        var s = BoardSpec.Validate(SystemBoard.Build());
        Assert.True(s.Ok, string.Join("; ", s.Errors));
        // Briefing — both with and without a calendar source.
        var bNoCal = BoardSpec.Validate(BriefingBoard.Build("London", null, "Monday, 1 July"));
        Assert.True(bNoCal.Ok, string.Join("; ", bNoCal.Errors));
        var bCal = BoardSpec.Validate(BriefingBoard.Build("London", "mcp_google_workspace_list_calendar_events", "Monday, 1 July"));
        Assert.True(bCal.Ok, string.Join("; ", bCal.Errors));
    }

    /// <summary>Dev helper (gated by AXON_DUMP_BRIEFING=1): dumps the Daily Briefing board with seeded data.</summary>
    [Fact]
    public void Dump_BriefingBoard_Html_ForBrowserSmoke()
    {
        if (Environment.GetEnvironmentVariable("AXON_DUMP_BRIEFING") != "1") return;
        var spec = System.Text.Json.Nodes.JsonNode.Parse(
            BriefingBoard.Build("London", "mcp_google_workspace_list_calendar_events", "Monday, 1 July"))!.AsObject();
        var items = new System.Text.Json.Nodes.JsonArray();
        (string t, string sub, string meta)[] news =
        {
            ("Markets climb as tech rallies into the close", "Investors shrug off rate worries", "Bloomberg · 8m ago"),
            ("Talks resume in push for regional ceasefire", "Diplomats meet for a third round", "Reuters · 21m ago"),
            ("New AI model tops every reasoning benchmark", "A claimed step-change in capability", "The Verge · 34m ago"),
        };
        int hi = 0;
        foreach (var n in news)
            items.Add(new System.Text.Json.Nodes.JsonObject { ["title"] = n.t, ["sub"] = n.sub, ["meta"] = n.meta, ["href"] = $"https://news.example.com/{++hi}" });
        System.Text.Json.Nodes.JsonObject Item(string id, string text, bool done) =>
            new() { ["id"] = id, ["text"] = text, ["checked"] = done, ["label"] = text, ["title"] = (done ? "✓ " : "") + text };
        var tasksItems = new System.Text.Json.Nodes.JsonArray { Item("t1", "Call the dentist", false), Item("t2", "File expenses", false), Item("t3", "Book flights", true) };
        var groceryItems = new System.Text.Json.Nodes.JsonArray { Item("g1", "Milk", false), Item("g2", "Eggs", false), Item("g3", "Bread", true) };
        var recallItems = new System.Text.Json.Nodes.JsonArray {
            new System.Text.Json.Nodes.JsonObject { ["id"] = "r1", ["title"] = "Q3 planning doc", ["sub"] = "Chrome", ["meta"] = "12m ago" },
            new System.Text.Json.Nodes.JsonObject { ["id"] = "r2", ["title"] = "Invoice #4821", ["sub"] = "Acrobat", ["meta"] = "1h ago" },
        };
        spec["data"] = new System.Text.Json.Nodes.JsonObject
        {
            ["wx"] = new System.Text.Json.Nodes.JsonObject { ["price"] = 19.8, ["name"] = "London, GB — Clear sky, wind 11 km/h" },
            ["t"] = new System.Text.Json.Nodes.JsonObject { ["lists"] = new System.Text.Json.Nodes.JsonArray {
                new System.Text.Json.Nodes.JsonObject { ["name"] = "tasks", ["kind"] = "todo", ["items"] = tasksItems, ["remaining"] = 2 },
                new System.Text.Json.Nodes.JsonObject { ["name"] = "grocery", ["kind"] = "grocery", ["items"] = groceryItems, ["remaining"] = 2 },
            } },
            ["news"] = new System.Text.Json.Nodes.JsonObject { ["items"] = items },
            ["recall"] = new System.Text.Json.Nodes.JsonObject { ["items"] = recallItems },
            ["cal"] = new System.Text.Json.Nodes.JsonObject { ["events"] = new System.Text.Json.Nodes.JsonArray {
                new System.Text.Json.Nodes.JsonObject { ["summary"] = "SIPUP Daily Meet", ["start"] = "9:00 AM" },
                new System.Text.Json.Nodes.JsonObject { ["summary"] = "Design review", ["start"] = "2:00 PM" },
            } },
        };
        string html = CanvasTemplateSpec.BuildSpec("Daily Briefing", spec.ToJsonString(), "board");
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axon-briefing-smoke.html");
        System.IO.File.WriteAllText(path, html);
        Assert.True(System.IO.File.Exists(path));
    }

    /// <summary>Dev helper (gated by AXON_DUMP_SYSTEM=1): dumps the System board with seeded stats.</summary>
    [Fact]
    public void Dump_SystemBoard_Html_ForBrowserSmoke()
    {
        if (Environment.GetEnvironmentVariable("AXON_DUMP_SYSTEM") != "1") return;
        var spec = System.Text.Json.Nodes.JsonNode.Parse(SystemBoard.Build())!.AsObject();
        spec["data"] = new System.Text.Json.Nodes.JsonObject
        {
            ["sys"] = new System.Text.Json.Nodes.JsonObject
            {
                ["memoryUsedPercent"] = 63.4, ["batteryPercent"] = 82,
                ["drives"] = new System.Text.Json.Nodes.JsonArray {
                    new System.Text.Json.Nodes.JsonObject { ["name"] = "C:", ["freeGB"] = 142.6, ["totalGB"] = 475.0 },
                    new System.Text.Json.Nodes.JsonObject { ["name"] = "D:", ["freeGB"] = 880.1, ["totalGB"] = 1862.0 },
                },
            },
            ["procs"] = new System.Text.Json.Nodes.JsonArray {
                new System.Text.Json.Nodes.JsonObject { ["name"] = "chrome", ["workingSetMB"] = 2140.5, ["pid"] = 11234 },
                new System.Text.Json.Nodes.JsonObject { ["name"] = "Code", ["workingSetMB"] = 1380.2, ["pid"] = 8821 },
                new System.Text.Json.Nodes.JsonObject { ["name"] = "Axon", ["workingSetMB"] = 612.8, ["pid"] = 9001 },
                new System.Text.Json.Nodes.JsonObject { ["name"] = "dwm", ["workingSetMB"] = 240.1, ["pid"] = 1240 },
            },
        };
        string html = CanvasTemplateSpec.BuildSpec("System — this PC", spec.ToJsonString(), "board");
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axon-system-smoke.html");
        System.IO.File.WriteAllText(path, html);
        Assert.True(System.IO.File.Exists(path));
    }

    /// <summary>Dev helper (gated by AXON_DUMP_WEATHER=1): dumps the weather board with seeded current + 7-day forecast.</summary>
    [Fact]
    public void Dump_WeatherBoard_Html_ForBrowserSmoke()
    {
        if (Environment.GetEnvironmentVariable("AXON_DUMP_WEATHER") != "1") return;
        var spec = System.Text.Json.Nodes.JsonNode.Parse(WeatherBoard.Build("London"))!.AsObject();
        var series = new System.Text.Json.Nodes.JsonArray();
        double[] temps = { 14.2, 13.8, 13.5, 13.9, 15.1, 17.4, 19.8, 21.6, 22.9, 23.4, 23.1, 22.0 };
        long t0 = 1751155200;
        for (int i = 0; i < temps.Length; i++)
            series.Add(new System.Text.Json.Nodes.JsonObject { ["t"] = t0 + i * 3600, ["v"] = temps[i] });
        var daily = new System.Text.Json.Nodes.JsonArray();
        (string d, double mx, double mn, string c)[] days = {
            ("Mon 29 Jun", 23.4, 14.2, "Clear sky"), ("Tue 30 Jun", 25.6, 15.0, "Rain"),
            ("Wed 1 Jul", 22.0, 13.8, "Overcast"), ("Thu 2 Jul", 24.8, 14.6, "Showers"),
            ("Fri 3 Jul", 27.1, 16.3, "Clear sky"), ("Sat 4 Jul", 26.0, 15.9, "Mainly clear"),
            ("Sun 5 Jul", 21.5, 13.1, "Thunderstorm"),
        };
        foreach (var (d, mx, mn, c) in days)
            daily.Add(new System.Text.Json.Nodes.JsonObject { ["date"] = d, ["max"] = mx, ["min"] = mn, ["cond"] = c });
        spec["data"]!["wx"] = new System.Text.Json.Nodes.JsonObject
        {
            ["price"] = 19.8, ["name"] = "London, GB — Clear sky, wind 11 km/h",
            ["currencyOrUnit"] = "°C", ["series"] = series, ["daily"] = daily,
        };
        string html = CanvasTemplateSpec.BuildSpec("Weather — London", spec.ToJsonString(), "board");
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axon-weather-smoke.html");
        System.IO.File.WriteAllText(path, html);
        Assert.True(System.IO.File.Exists(path));
    }

    /// <summary>Dev helper (gated by AXON_DUMP_MARKET=1): dumps a market dashboard to eyeball the HUD on charts/stats/tables.</summary>
    [Fact]
    public void Dump_MarketBoard_Html_ForBrowserSmoke()
    {
        if (Environment.GetEnvironmentVariable("AXON_DUMP_MARKET") != "1") return;
        var spec = System.Text.Json.Nodes.JsonNode.Parse(MarketBoard.Build("stock", "AAPL"))!.AsObject();
        // Seed live data so the ticker / candlestick / stats render with real-ish values.
        var series = new System.Text.Json.Nodes.JsonArray();
        double[] closes = { 211.4, 212.8, 212.1, 213.6, 214.9, 214.2, 215.8, 216.4, 215.9, 216.42 };
        long t0 = 1751200000;
        for (int i = 0; i < closes.Length; i++)
        {
            double c = closes[i], o = i == 0 ? c : closes[i - 1];
            series.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["t"] = t0 + i * 1800, ["o"] = o,
                ["h"] = System.Math.Max(o, c) + 0.6, ["l"] = System.Math.Min(o, c) - 0.5,
                ["c"] = c, ["v"] = 1000000 + i * 50000,
            });
        }
        spec["data"]!["mkt"] = new System.Text.Json.Nodes.JsonObject
        {
            ["symbol"] = "AAPL", ["name"] = "Apple Inc.", ["price"] = 216.42, ["change"] = 5.02,
            ["changePct"] = 2.38, ["currencyOrUnit"] = "USD", ["updated"] = "2026-06-29T16:00:00Z", ["series"] = series,
        };
        string html = CanvasTemplateSpec.BuildSpec("AAPL — Live", spec.ToJsonString(), "board");
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axon-market-smoke.html");
        System.IO.File.WriteAllText(path, html);
        Assert.True(System.IO.File.Exists(path));
    }

    /// <summary>Dev helper (gated by AXON_DUMP_MAPCMP=1): dumps a map + compare board to eyeball those components.</summary>
    [Fact]
    public void Dump_MapCompare_Html_ForBrowserSmoke()
    {
        if (Environment.GetEnvironmentVariable("AXON_DUMP_MAPCMP") != "1") return;
        const string spec = """
            {"v":2,"title":"Paris · iPhone 16 vs Galaxy S25",
             "body":[
               {"t":"map","lat":48.8584,"lon":2.2945,"zoom":14,"span":7,"rows":3},
               {"t":"section","title":"Where","span":5,"rows":3,"body":[
                 {"t":"kv","pairs":[{"k":"Place","v":"Eiffel Tower"},{"k":"City","v":"Paris, FR"},
                   {"k":"Lat/Lon","v":"48.8584, 2.2945"},{"k":"Open","v":"09:00 – 23:45"}]}
               ]},
               {"t":"compare","span":12,"a":{"name":"iPhone 16"},"b":{"name":"Galaxy S25"},"rows":[
                 {"label":"Price","a":"$799","b":"$899","better":"a"},
                 {"label":"Display","a":"6.1\" OLED","b":"6.2\" AMOLED","better":"b"},
                 {"label":"Battery","a":"20h video","b":"24h video","better":"b"},
                 {"label":"Weight","a":"170 g","b":"168 g","better":"b"},
                 {"label":"Chip","a":"A18","b":"Snapdragon 8 Elite"}
               ]}
             ]}
            """;
        string html = CanvasTemplateSpec.BuildSpec("Paris · iPhone 16 vs Galaxy S25", spec, "board");
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axon-mapcmp-smoke.html");
        System.IO.File.WriteAllText(path, html);
        Assert.True(System.IO.File.Exists(path));
    }

    /// <summary>Live (gated by AXON_NEWS_LIVE=1): proves the real news fetch returns headlines.</summary>
    [Fact]
    public async Task Live_FetchNews_ReturnsItems()
    {
        if (Environment.GetEnvironmentVariable("AXON_NEWS_LIVE") != "1") return;
        using var reader = new DataLookupReader();
        var items = await reader.FetchNewsAsync("world");
        Assert.NotEmpty(items);
        Assert.All(items, i =>
        {
            Assert.False(string.IsNullOrWhiteSpace(i.Title));
            Assert.StartsWith("http", i.Url);
        });
    }

    [Fact]
    public void Dump_NewsBoard_Html_ForBrowserSmoke()
    {
        if (Environment.GetEnvironmentVariable("AXON_DUMP_NEWS_HTML") != "1") return;
        var stream = MediaCatalog.PickByTopic("world")!;
        var sources = MediaCatalog.SourcesByTopic("world");
        var spec = System.Text.Json.Nodes.JsonNode.Parse(NewsBoard.Build("world", stream, sources, keepLive: false))!.AsObject();
        // Seed realistic headlines so the rendered board shows the list look.
        var items = new System.Text.Json.Nodes.JsonArray();
        (string t, string sub, string meta)[] samples =
        {
            ("Markets climb as tech rallies into the close", "Investors shrug off rate worries", "Bloomberg · 8m ago"),
            ("Talks resume in push for regional ceasefire", "Diplomats meet for a third round", "Reuters · 21m ago"),
            ("New AI model tops every reasoning benchmark", "A claimed step-change in capability", "The Verge · 34m ago"),
            ("Storm system to bring heavy rain this weekend", "Coastal warnings issued overnight", "AP · 52m ago"),
            ("Quarter-final upset sends the home crowd wild", "Underdogs win on a last-minute goal", "ESPN · 1h ago"),
            ("Central bank holds rates, signals caution ahead", "Markets had priced in a pause", "FT · 2h ago"),
        };
        int hi = 0;
        foreach (var s in samples)
            items.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["title"] = s.t, ["sub"] = s.sub, ["meta"] = s.meta,
                ["href"] = $"https://news.example.com/story/{++hi}", // real news_lookup items carry the article URL
            });
        spec["data"]!["news"]!["items"] = items;
        string html = CanvasTemplateSpec.BuildSpec("World News — Live", spec.ToJsonString(), "board");
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axon-news-smoke.html");
        System.IO.File.WriteAllText(path, html);
        Assert.True(System.IO.File.Exists(path));
    }
}
