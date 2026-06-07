using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Axon.Core;

namespace Axon.Perception;

/// <summary>Thrown when a web request is refused for a safety reason (bad scheme, SSRF/private host, too many redirects, oversized/non-text body).</summary>
public sealed class WebAccessException : Exception
{
    public WebAccessException(string message) : base(message) { }
}

/// <summary>One fetched page: the FINAL url (after redirects) and the extracted readable text.</summary>
public sealed record WebPage(string Url, string Text);

/// <summary>One web-search hit.</summary>
public sealed record WebSearchResult(string Title, string Url, string Snippet);

/// <summary>
/// Read-only web access for the <c>read_url</c> + <c>web_search</c> tools (AXON_PRD.md — world knowledge).
/// Fetches a page or runs a no-key DuckDuckGo HTML search, extracts readable text, and hands it back for the
/// orchestrator to route through the §12 untrusted-content reader (the tools mark their results untrusted).
///
/// <para>Mirrors the injectable-<see cref="HttpClient"/> pattern of <c>VisionGroundingClient</c>/<c>ElevenLabsService</c>:
/// the public ctor owns a hardened <see cref="HttpClient"/> (no auto-redirect, SSRF-pinned <c>ConnectCallback</c>);
/// an internal ctor takes an <see cref="HttpClient"/> over a fake transport so the extraction/parse/redirect/SSRF
/// logic is unit-testable offline. The SSRF guard, HTML→text extraction, and DDG parsing are PURE internal
/// statics, also tested directly.</para>
///
/// <para><b>Egress safety</b> (the real §12 control for an IN-PROCESS tool — the <c>EgressBroker</c> only confines
/// sandboxed skills): http/https only; the host must NOT resolve to a loopback/private/link-local/ULA/metadata
/// address (blocks SSRF to internal services + <c>169.254.169.254</c>); redirects are followed manually (≤5) and
/// each hop re-validated; the body is size-capped and only HTML/text content types are read; a realistic
/// User-Agent + timeout. In production the connection is additionally pinned to the validated IP via
/// <c>ConnectCallback</c> to close the DNS-rebind TOCTOU window.</para>
/// </summary>
public sealed class WebReader : IDisposable
{
    public const int DefaultSearchResults = 5;
    public const int MaxSearchResults = 10;

    private const int MaxBodyBytes = 2 * 1024 * 1024;   // 2 MB cap on a fetched body
    private const int MaxExtractChars = 20_000;         // cap on extracted text (the reader distills further)
    private const int MaxRedirects = 5;
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";
    private const string DdgHtmlEndpoint = "https://html.duckduckgo.com/html/";
    private const string DdgLiteEndpoint = "https://lite.duckduckgo.com/lite/";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public WebReader()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,                          // we follow + re-validate each hop ourselves
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            ConnectCallback = SsrfGuardedConnectAsync,          // pin the socket to a validated public IP
        };
        _http = new HttpClient(handler) { Timeout = RequestTimeout };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,text/plain;q=0.9,*/*;q=0.5");
        _ownsHttp = true;
    }

    /// <summary>Test/DI seam: inject an <see cref="HttpClient"/> over a fake transport (no real network).</summary>
    internal WebReader(HttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _ownsHttp = false;
    }

    // ── read_url ─────────────────────────────────────────────────────────────

    /// <summary>Fetches an http(s) URL (SSRF-guarded, redirects re-validated) and extracts its readable text.</summary>
    public async Task<WebPage> ReadUrlAsync(string url, CancellationToken ct = default)
    {
        Uri uri = ParseHttpUrl(url);

        for (int hop = 0; ; hop++)
        {
            if (hop > MaxRedirects)
                throw new WebAccessException("Too many redirects.");

            await ResolveAndValidateAsync(uri.Host, ct).ConfigureAwait(false); // pre-flight SSRF (also clean errors)

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using HttpResponseMessage resp =
                await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (IsRedirect(resp.StatusCode) && resp.Headers.Location is { } loc)
            {
                uri = ParseHttpUrl(new Uri(uri, loc).ToString()); // resolve relative + re-check scheme; loop re-validates host
                continue;
            }

            resp.EnsureSuccessStatusCode();

            string? mime = resp.Content.Headers.ContentType?.MediaType;
            bool isHtml = mime is "text/html" or "application/xhtml+xml";
            // Plain-text-ish bodies we return mostly as-is (JSON especially — IP-geolocation / weather / other
            // public APIs return application/json, and "read a JSON endpoint to get a fact" is a core capability).
            bool isText = mime is null or "text/plain" or "application/json" or "text/json"
                or "application/xml" or "text/xml" or "application/javascript" or "text/csv" or "application/ld+json";
            if (!isHtml && !isText)
                throw new WebAccessException($"Unsupported content type '{mime}' (only HTML, text, and JSON can be read).");

            string body = await ReadCappedAsync(resp.Content, ct).ConfigureAwait(false);
            string text = isHtml ? ExtractReadableText(body) : CollapseWhitespace(body);
            if (text.Length > MaxExtractChars)
                text = text[..MaxExtractChars] + "\n[truncated — page longer than the read limit]";

            return new WebPage(uri.ToString(), text);
        }
    }

    // ── web_search ───────────────────────────────────────────────────────────

    /// <summary>
    /// Runs a no-key DuckDuckGo search and returns the top results. Tries the HTML endpoint first; if it errors
    /// (e.g. a bot-challenge) OR yields zero results (common for some queries like "weather …", where the regular
    /// result list is sparse), falls back to the simpler, more stable <c>lite</c> endpoint. Logs the 0-result /
    /// fallback cases so a flaky search is visible in the log rather than silently surfacing as "I can't".
    /// </summary>
    public async Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int count, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new WebAccessException("Empty search query.");

        count = Math.Clamp(count <= 0 ? DefaultSearchResults : count, 1, MaxSearchResults);
        string esc = Uri.EscapeDataString(query);

        // The endpoint hosts are fixed constants we control (the query is only a `q` PARAMETER, never the host), so
        // there is no SSRF surface here — no per-call host validation needed (the ConnectCallback still pins in prod).
        IReadOnlyList<WebSearchResult> results = Array.Empty<WebSearchResult>();
        try
        {
            results = await FetchSearchAsync(DdgHtmlEndpoint + "?q=" + esc + "&kl=us-en", ParseDuckDuckGoHtml, count, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Log($"[Web] DDG html endpoint failed for \"{query}\": {ex.Message} — trying lite");
        }

        if (results.Count > 0)
            return results;

        Logger.Log($"[Web] DDG html → 0 results for \"{query}\"; trying the lite endpoint");
        try
        {
            results = await FetchSearchAsync(DdgLiteEndpoint + "?q=" + esc + "&kl=us-en", ParseDuckDuckGoLiteHtml, count, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new WebAccessException($"Web search is unavailable right now ({ex.Message}).");
        }

        if (results.Count == 0)
            Logger.Log($"[Web] DDG lite → 0 results for \"{query}\" too");
        return results;
    }

    private async Task<IReadOnlyList<WebSearchResult>> FetchSearchAsync(
        string url, Func<string, int, IReadOnlyList<WebSearchResult>> parse, int count, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
        using HttpResponseMessage resp =
            await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string html = await ReadCappedAsync(resp.Content, ct).ConfigureAwait(false);
        return parse(html, count);
    }

    // ── SSRF guard (pure + connect-time pin) ───────────────────────────────────

    /// <summary>Parses + validates a user/model-supplied URL: absolute, http/https only.</summary>
    internal static Uri ParseHttpUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new WebAccessException("Empty URL.");
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
            throw new WebAccessException($"Not a valid absolute URL: '{url}'.");
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new WebAccessException($"Refused scheme '{uri.Scheme}' — only http and https are allowed.");
        return uri;
    }

    /// <summary>
    /// Resolves <paramref name="host"/> (a literal IP is used as-is, with no DNS) and throws
    /// <see cref="WebAccessException"/> if it is <c>localhost</c>, fails to resolve, or ANY resolved address is a
    /// loopback/private/link-local/ULA/metadata/unspecified address. Returns the validated addresses.
    /// </summary>
    internal static async Task<IReadOnlyList<IPAddress>> ResolveAndValidateAsync(string host, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new WebAccessException("Empty host.");
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            throw new WebAccessException("Refused: localhost is not allowed.");

        IPAddress[] addrs = IPAddress.TryParse(host, out IPAddress? literal)
            ? new[] { literal }
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

        if (addrs.Length == 0)
            throw new WebAccessException($"Refused: '{host}' did not resolve to any address.");
        foreach (IPAddress a in addrs)
            if (IsBlockedIp(a))
                throw new WebAccessException($"Refused: '{host}' resolves to a private/local address, which is not allowed.");
        return addrs;
    }

    /// <summary>True for loopback/private/link-local/ULA/CGNAT/multicast/unspecified addresses (the SSRF blocklist). Pure.</summary>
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
                || (b[0] == 169 && b[1] == 254)                    // 169.254.0.0/16 incl. 169.254.169.254 metadata
                || (b[0] == 100 && b[1] is >= 64 and <= 127)       // 100.64.0.0/10 CGNAT
                || b[0] >= 224;                                    // 224.0.0.0/4 multicast + 240/4 reserved
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6Any)) return true;         // ::
            byte first = ip.GetAddressBytes()[0];
            return (first & 0xFE) == 0xFC;                         // fc00::/7 unique-local
        }
        return true; // unknown family — fail closed
    }

    /// <summary>Connect-time SSRF pin: validates the target host and dials EXACTLY a validated IP (closes the DNS-rebind TOCTOU).</summary>
    private static async ValueTask<Stream> SsrfGuardedConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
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

    private static async Task<string> ReadCappedAsync(HttpContent content, CancellationToken ct)
    {
        await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while (ms.Length < MaxBodyBytes &&
               (read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            int take = (int)Math.Min(read, MaxBodyBytes - ms.Length);
            ms.Write(buffer, 0, take);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    // ── HTML → text + DDG parse (pure) ─────────────────────────────────────────

    private static readonly RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.Singleline;
    private static readonly TimeSpan RxTimeout = TimeSpan.FromSeconds(3);
    private static readonly Regex RxScript = new(@"<script\b[^>]*>.*?</script>", Opts, RxTimeout);
    private static readonly Regex RxStyle = new(@"<style\b[^>]*>.*?</style>", Opts, RxTimeout);
    private static readonly Regex RxComment = new(@"<!--.*?-->", Opts, RxTimeout);
    private static readonly Regex RxBlock = new(@"<\s*(br|/p|/div|/h[1-6]|/li|/tr|/section|/article)\s*/?>", Opts, RxTimeout);
    private static readonly Regex RxTag = new(@"<[^>]+>", Opts, RxTimeout);

    /// <summary>Strips scripts/styles/comments/tags from HTML, decodes entities, and collapses whitespace to readable text. Pure.</summary>
    internal static string ExtractReadableText(string html)
    {
        if (string.IsNullOrEmpty(html))
            return "";
        string s = RxScript.Replace(html, " ");
        s = RxStyle.Replace(s, " ");
        s = RxComment.Replace(s, " ");
        s = RxBlock.Replace(s, "\n");      // turn block-closers into line breaks for readability
        s = RxTag.Replace(s, " ");          // strip the remaining tags
        s = WebUtility.HtmlDecode(s);
        return CollapseWhitespace(s);
    }

    /// <summary>Collapses runs of spaces/blank lines so distillation sees clean text. Pure.</summary>
    internal static string CollapseWhitespace(string s)
    {
        if (string.IsNullOrEmpty(s))
            return "";
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            sb.Append(c == '\t' || c == '\f' || c == '\v' || c == '\r' ? ' ' : c);
        string t = sb.ToString();
        t = Regex.Replace(t, "[ ]{2,}", " ");
        t = Regex.Replace(t, " *\n *", "\n");
        t = Regex.Replace(t, "\n{3,}", "\n\n");
        return t.Trim();
    }

    private static readonly Regex RxResultAnchor =
        new(@"<a\b[^>]*class=""[^""]*result__a[^""]*""[^>]*href=""(?<href>[^""]*)""[^>]*>(?<title>.*?)</a>", Opts, RxTimeout);
    private static readonly Regex RxResultSnippet =
        new(@"<a\b[^>]*class=""[^""]*result__snippet[^""]*""[^>]*>(?<snip>.*?)</a>", Opts, RxTimeout);

    /// <summary>Parses DuckDuckGo HTML results into the top-N (title/url/snippet), de-wrapping DDG redirect links. Pure.</summary>
    internal static IReadOnlyList<WebSearchResult> ParseDuckDuckGoHtml(string html, int max)
    {
        if (string.IsNullOrEmpty(html) || max <= 0)
            return Array.Empty<WebSearchResult>();

        var snippets = new List<string>();
        foreach (Match m in RxResultSnippet.Matches(html))
            snippets.Add(StripToText(m.Groups["snip"].Value));

        var results = new List<WebSearchResult>();
        int i = 0;
        foreach (Match m in RxResultAnchor.Matches(html))
        {
            if (results.Count >= max)
                break;
            string title = StripToText(m.Groups["title"].Value);
            string url = ResolveDdgRedirect(WebUtility.HtmlDecode(m.Groups["href"].Value));
            string snippet = i < snippets.Count ? snippets[i] : "";
            i++;
            if (!string.IsNullOrWhiteSpace(title))
                results.Add(new WebSearchResult(title, url, snippet));
        }
        return results;
    }

    // The `lite` endpoint uses a flat table: result links carry class `result-link` (attribute order varies, so
    // we match the class anywhere in the tag and pull href separately), snippets sit in <td class="result-snippet">.
    private static readonly Regex RxLiteAnchor = new(@"<a\b(?<attrs>[^>]*result-link[^>]*)>(?<title>.*?)</a>", Opts, RxTimeout);
    private static readonly Regex RxHref = new(@"href=""(?<href>[^""]*)""", Opts, RxTimeout);
    private static readonly Regex RxLiteSnippet = new(@"<td\b[^>]*class=""[^""]*result-snippet[^""]*""[^>]*>(?<snip>.*?)</td>", Opts, RxTimeout);

    /// <summary>Parses DuckDuckGo LITE HTML results into the top-N (title/url/snippet). Pure. Used as the fallback when the html endpoint is sparse/blocked.</summary>
    internal static IReadOnlyList<WebSearchResult> ParseDuckDuckGoLiteHtml(string html, int max)
    {
        if (string.IsNullOrEmpty(html) || max <= 0)
            return Array.Empty<WebSearchResult>();

        var snippets = new List<string>();
        foreach (Match m in RxLiteSnippet.Matches(html))
            snippets.Add(StripToText(m.Groups["snip"].Value));

        var results = new List<WebSearchResult>();
        int i = 0;
        foreach (Match m in RxLiteAnchor.Matches(html))
        {
            if (results.Count >= max)
                break;
            string title = StripToText(m.Groups["title"].Value);
            Match href = RxHref.Match(m.Groups["attrs"].Value);
            string url = href.Success ? ResolveDdgRedirect(WebUtility.HtmlDecode(href.Groups["href"].Value)) : "";
            string snippet = i < snippets.Count ? snippets[i] : "";
            i++;
            if (!string.IsNullOrWhiteSpace(title))
                results.Add(new WebSearchResult(title, url, snippet));
        }
        return results;
    }

    /// <summary>DuckDuckGo wraps result links as <c>//duckduckgo.com/l/?uddg=&lt;urlencoded real url&gt;</c>; unwrap to the real URL. Pure.</summary>
    internal static string ResolveDdgRedirect(string href)
    {
        if (string.IsNullOrEmpty(href))
            return "";
        int idx = href.IndexOf("uddg=", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            string rest = href[(idx + 5)..];
            int amp = rest.IndexOf('&');
            if (amp >= 0)
                rest = rest[..amp];
            return WebUtility.UrlDecode(rest);
        }
        return href.StartsWith("//", StringComparison.Ordinal) ? "https:" + href : href;
    }

    private static string StripToText(string htmlFragment) =>
        CollapseWhitespace(WebUtility.HtmlDecode(RxTag.Replace(htmlFragment, " ")));

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
