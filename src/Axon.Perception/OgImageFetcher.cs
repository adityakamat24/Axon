using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Axon.Core;

namespace Axon.Perception;

/// <summary>
/// Fetches article pages' <c>og:image</c> URLs for APP-SIDE board thumbnail enrichment — zero LLM involvement,
/// and the fetched HTML NEVER enters any model context (only an image URL is regex-extracted and dropped into
/// display-only board HTML, the same trust level as the article link the user can already click). Network posture
/// mirrors <see cref="WebReader"/>: http(s) only, the connect-time SSRF pin (private/local/link-local addresses
/// refused via <see cref="WebReader.ResolveAndValidateAsync"/>), no auto-redirects, tight caps — 1.5s per request,
/// 64KB read (og tags live in &lt;head&gt;), small parallel fan-out with a total wall budget. Misses just mean
/// "no thumbnail"; every failure is swallowed.
/// </summary>
public sealed class OgImageFetcher : IDisposable
{
    private const int MaxHeadBytes = 64 * 1024;
    private const int MaxParallel = 4;
    private static readonly TimeSpan PerRequestTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan TotalBudget = TimeSpan.FromMilliseconds(2500);

    private readonly HttpClient _http;

    public OgImageFetcher()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, // a redirect target is a different (unvalidated) host — skip, not follow
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromMilliseconds(1200),
            ConnectCallback = GuardedConnectAsync,
        };
        _http = new HttpClient(handler) { Timeout = PerRequestTimeout };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AxonThumbs/1.0");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html");
    }

    /// <summary>SSRF pin (mirrors WebReader): dial only a validated PUBLIC address for the requested host.</summary>
    private static async ValueTask<System.IO.Stream> GuardedConnectAsync(
        SocketsHttpConnectionContext context, CancellationToken ct)
    {
        IReadOnlyList<IPAddress> addrs =
            await WebReader.ResolveAndValidateAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addrs[0], context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Fetches og:images for up to <see cref="BoardThumbs.MaxCandidates"/> article URLs in parallel, within a
    /// hard total budget. Returns url → imageUrl for the hits only. Never throws.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> FetchManyAsync(
        IReadOnlyList<string> articleUrls, CancellationToken ct = default)
    {
        var results = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        if (articleUrls.Count == 0)
            return results;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TotalBudget);
        using var throttle = new SemaphoreSlim(MaxParallel);

        Task[] tasks = articleUrls.Select(async url =>
        {
            await throttle.WaitAsync(budget.Token).ConfigureAwait(false);
            try
            {
                if (await FetchOneAsync(url, budget.Token).ConfigureAwait(false) is { } img)
                    results[url] = img;
            }
            catch { /* miss — no thumbnail for this card */ }
            finally { throttle.Release(); }
        }).ToArray();

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch { /* budget elapsed — keep whatever landed */ }
        return results;
    }

    private async Task<string?> FetchOneAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;

        using var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;
        string? mediaType = resp.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null && !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
            return null;

        // Read only the head-ish prefix — og tags live there; never the whole page.
        using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buf = new byte[MaxHeadBytes];
        int total = 0;
        while (total < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return ExtractOgImage(Encoding.UTF8.GetString(buf, 0, total));
    }

    private static readonly Regex OgImage = new(
        "<meta[^>]+(?:property|name)\\s*=\\s*[\"'](?:og:image|og:image:url|twitter:image)[\"'][^>]*?content\\s*=\\s*[\"']([^\"']+)[\"']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OgImageContentFirst = new(
        "<meta[^>]+content\\s*=\\s*[\"']([^\"']+)[\"'][^>]*?(?:property|name)\\s*=\\s*[\"'](?:og:image|og:image:url|twitter:image)[\"']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// PURE: the page's social-preview image URL (og:image, then twitter:image), attribute order tolerant.
    /// Absolute http(s) only — a relative or scripty value yields null (a broken/abusive img is worse than none).
    /// </summary>
    public static string? ExtractOgImage(string htmlHead)
    {
        if (string.IsNullOrEmpty(htmlHead))
            return null;

        Match m = OgImage.Match(htmlHead);
        if (!m.Success) m = OgImageContentFirst.Match(htmlHead);
        if (!m.Success)
            return null;

        string raw = WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
        return Uri.TryCreate(raw, UriKind.Absolute, out Uri? img) &&
               (img.Scheme == Uri.UriSchemeHttp || img.Scheme == Uri.UriSchemeHttps)
            ? img.ToString()
            : null;
    }

    public void Dispose() => _http.Dispose();
}
