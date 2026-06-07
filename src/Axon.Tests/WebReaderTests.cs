using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of <see cref="WebReader"/> (AXON_PRD.md — world knowledge): the pure SSRF guard, HTML→text
/// extraction, and DuckDuckGo parsing, plus the HTTP path over an injected fake transport (no real network).
/// Proves the §12 egress safety (private/loopback/metadata/localhost + non-http + redirect-to-private are all
/// refused), that only HTML/text is read, and that search results parse. No LLM, no network, no spend.
/// </summary>
public sealed class WebReaderTests
{
    // ── fake transport ──────────────────────────────────────────────────────────
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<Uri> Requests { get; } = new();
        public ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(_responder(request));
        }
    }

    private static WebReader Reader(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        new(new HttpClient(new ScriptedHandler(responder)));

    private static HttpResponseMessage Html(string html, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private static HttpResponseMessage Redirect(string location)
    {
        var r = new HttpResponseMessage(HttpStatusCode.Found);
        r.Headers.Location = new Uri(location);
        return r;
    }

    // ── pure: IsBlockedIp ─────────────────────────────────────────────────────────
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]   // cloud metadata
    [InlineData("100.64.0.1")]        // CGNAT
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]         // multicast
    [InlineData("::1")]
    [InlineData("fc00::1")]           // ULA
    [InlineData("fe80::1")]           // link-local
    public void IsBlockedIp_BlocksPrivateAndSpecial(string ip) =>
        Assert.True(WebReader.IsBlockedIp(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("93.184.216.34")]     // example.com
    [InlineData("172.15.0.1")]        // just outside 172.16/12
    [InlineData("172.32.0.1")]
    [InlineData("2606:4700:4700::1111")] // public IPv6
    public void IsBlockedIp_AllowsPublic(string ip) =>
        Assert.False(WebReader.IsBlockedIp(IPAddress.Parse(ip)));

    // ── pure: ParseHttpUrl ─────────────────────────────────────────────────────────
    [Theory]
    [InlineData("file:///C:/secrets.txt")]
    [InlineData("ftp://example.com/x")]
    [InlineData("not a url")]
    [InlineData("/relative/path")]
    public void ParseHttpUrl_RejectsBad(string url) =>
        Assert.Throws<WebAccessException>(() => WebReader.ParseHttpUrl(url));

    [Theory]
    [InlineData("http://example.com/a")]
    [InlineData("https://example.com/a?b=c")]
    public void ParseHttpUrl_AcceptsHttp(string url)
    {
        var uri = WebReader.ParseHttpUrl(url);
        Assert.True(uri.Scheme is "http" or "https");
    }

    // ── pure: HTML extraction + DDG parse ──────────────────────────────────────────
    [Fact]
    public void ExtractReadableText_StripsScriptStyleTags_DecodesEntities()
    {
        string html =
            "<html><head><style>.x{color:red}</style></head><body>" +
            "<script>alert('x')</script><h1>Title</h1><p>Hello&amp; welcome</p></body></html>";
        string text = WebReader.ExtractReadableText(html);
        Assert.DoesNotContain("alert", text);
        Assert.DoesNotContain("color:red", text);
        Assert.Contains("Title", text);
        Assert.Contains("Hello& welcome", text);
        Assert.DoesNotContain("<", text);
    }

    [Fact]
    public void ResolveDdgRedirect_UnwrapsUddg()
    {
        string href = "//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fweather&rut=abc";
        Assert.Equal("https://example.com/weather", WebReader.ResolveDdgRedirect(href));
        Assert.Equal("https://x.org", WebReader.ResolveDdgRedirect("https://x.org"));
    }

    [Fact]
    public void ParseDuckDuckGoHtml_ParsesResults_AndHonorsMax()
    {
        string ddg =
            "<div class=\"result\"><a class=\"result__a\" href=\"//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fweather\">Weather in Springfield</a>" +
            "<a class=\"result__snippet\">Currently 72F and sunny.</a></div>" +
            "<div class=\"result\"><a class=\"result__a\" href=\"//duckduckgo.com/l/?uddg=https%3A%2F%2Fnews.example.org%2Fa\">News Today</a>" +
            "<a class=\"result__snippet\">Breaking news snippet.</a></div>";

        var all = WebReader.ParseDuckDuckGoHtml(ddg, 5);
        Assert.Equal(2, all.Count);
        Assert.Equal("Weather in Springfield", all[0].Title);
        Assert.Equal("https://example.com/weather", all[0].Url);
        Assert.Equal("Currently 72F and sunny.", all[0].Snippet);

        Assert.Single(WebReader.ParseDuckDuckGoHtml(ddg, 1));
    }

    [Fact]
    public void ParseDuckDuckGoLiteHtml_ParsesResults()
    {
        // lite markup: result links carry class result-link (attribute order varies), snippets in td.result-snippet.
        string lite =
            "<a rel=\"nofollow\" href=\"https://example.com/weather\" class=\"result-link\">Springfield Weather</a>" +
            "<td class=\"result-snippet\">72F and sunny right now.</td>" +
            "<a class=\"result-link\" href=\"https://news.example.org/a\">News</a>" +
            "<td class=\"result-snippet\">Headline snippet.</td>";
        var results = WebReader.ParseDuckDuckGoLiteHtml(lite, 5);
        Assert.Equal(2, results.Count);
        Assert.Equal("Springfield Weather", results[0].Title);
        Assert.Equal("https://example.com/weather", results[0].Url);
        Assert.Equal("72F and sunny right now.", results[0].Snippet);
        Assert.Single(WebReader.ParseDuckDuckGoLiteHtml(lite, 1));
    }

    // ── HTTP path: read_url ─────────────────────────────────────────────────────────
    [Fact]
    public async Task ReadUrl_ExtractsText_FromPublicIpHost()
    {
        // Literal public IP ⇒ no DNS in the test; passes the SSRF check, the fake handler returns HTML.
        using var reader = Reader(_ => Html("<h1>Hi</h1><p>Body text here.</p><script>x()</script>"));
        WebPage page = await reader.ReadUrlAsync("http://93.184.216.34/page");
        Assert.Contains("Hi", page.Text);
        Assert.Contains("Body text here.", page.Text);
        Assert.DoesNotContain("x()", page.Text);
    }

    [Theory]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://10.0.0.5/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://localhost/")]
    public async Task ReadUrl_BlocksPrivateAndLocalHosts(string url)
    {
        using var reader = Reader(_ => Html("should never be fetched"));
        await Assert.ThrowsAsync<WebAccessException>(() => reader.ReadUrlAsync(url));
    }

    [Fact]
    public async Task ReadUrl_BlocksNonHttpScheme()
    {
        using var reader = Reader(_ => Html("x"));
        await Assert.ThrowsAsync<WebAccessException>(() => reader.ReadUrlAsync("file:///C:/secrets.txt"));
    }

    [Fact]
    public async Task ReadUrl_RedirectToPrivate_IsBlocked()
    {
        // A public URL 302s to a private address — the next hop must be re-validated and refused.
        using var reader = Reader(req =>
            req.RequestUri!.Host == "93.184.216.34"
                ? Redirect("http://169.254.169.254/latest/meta-data/")
                : Html("SECRET METADATA"));
        await Assert.ThrowsAsync<WebAccessException>(() => reader.ReadUrlAsync("http://93.184.216.34/start"));
    }

    [Fact]
    public async Task ReadUrl_RejectsNonTextContentType()
    {
        using var reader = Reader(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) };
            r.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return r;
        });
        await Assert.ThrowsAsync<WebAccessException>(() => reader.ReadUrlAsync("http://93.184.216.34/img.png"));
    }

    [Fact]
    public async Task ReadUrl_AcceptsJson_ForApiEndpoints()
    {
        // IP-geolocation / weather / other public APIs return application/json — "read a JSON endpoint to get a
        // fact" is a core capability (e.g. resolving the user's city for "ramen near me"), so it must be allowed.
        using var reader = Reader(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{ \"city\": \"Springfield\", \"region\": \"IL\" }", Encoding.UTF8, "application/json"),
            };
            return r;
        });
        WebPage page = await reader.ReadUrlAsync("http://93.184.216.34/json");
        Assert.Contains("Springfield", page.Text);
        Assert.Contains("city", page.Text);
    }

    [Fact]
    public async Task ReadUrl_CapsExtractedText()
    {
        string huge = "<p>" + new string('a', 60_000) + "</p>";
        using var reader = Reader(_ => Html(huge));
        WebPage page = await reader.ReadUrlAsync("http://93.184.216.34/big");
        Assert.Contains("truncated", page.Text);
        Assert.True(page.Text.Length < 21_000);
    }

    // ── HTTP path: web_search ────────────────────────────────────────────────────────
    [Fact]
    public async Task Search_ParsesResults_OverFakeDdg()
    {
        string ddg =
            "<a class=\"result__a\" href=\"//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fa\">Result One</a>" +
            "<a class=\"result__snippet\">Snippet one.</a>";
        using var reader = Reader(req =>
        {
            Assert.Equal("html.duckduckgo.com", req.RequestUri!.Host); // hits the fixed DDG host only
            return Html(ddg);
        });
        var results = await reader.SearchAsync("weather springfield", 5);
        Assert.Single(results);
        Assert.Equal("Result One", results[0].Title);
        Assert.Equal("https://example.com/a", results[0].Url);
    }
}
