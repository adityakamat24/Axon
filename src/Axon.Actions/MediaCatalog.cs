namespace Axon.Actions;

/// <summary>A curated free 24/7 news LIVE video stream (HLS .m3u8). Keyless, no API key.</summary>
public sealed record NewsStream(string Name, string Hls, string Poster, string Topic);

/// <summary>
/// Curated allowlist of FREE, keyless, 24/7 news LIVE video streams (HLS) for the <c>video</c> board
/// component — e.g. the live panel on a news board. These are public broadcaster web-player endpoints
/// that send permissive CORS (<c>Access-Control-Allow-Origin: *</c>) so hls.js can play them from a
/// board's opaque (NavigateToString) origin.
///
/// <para><b>Two hard requirements</b> (a stream that fails either is silently dead in the real app, so
/// neither shows up in a headless smoke):</para>
/// <list type="bullet">
///   <item><b>Permissive CORS</b> — hls.js fetches the manifest/segments via fetch() from the board's
///   opaque origin, so the stream MUST send <c>Access-Control-Allow-Origin: *</c>.</item>
///   <item><b>All-HTTPS, including variant playlists</b> — the board is a secure context, so a manifest
///   that points at an <c>http://</c> variant/segment is BLOCKED as mixed content. (This is exactly why
///   France 24's stream was dropped: its https master listed an <c>http://</c> akamai variant, so the
///   video silently failed with "unavailable" while the manifest itself loaded fine.)</item>
/// </list>
///
/// <para>URLs can rot (broadcasters rotate CDN paths). This is the SINGLE place to fix them — keep the
/// list small and VERIFIED. Each endpoint below was checked reachable + CORS:* + all-https on 2026-06-29.
/// The board emits the whole list as a <c>sources[]</c> fallback chain, so if the primary is geo-blocked
/// for a given user, hls.js falls through to the next automatically.</para>
/// </summary>
public static class MediaCatalog
{
    public static IReadOnlyList<NewsStream> NewsStreams { get; } = new[]
    {
        // Deutsche Welle (DW) English — rolling world + business news. Adaptive master playlist with
        // RELATIVE (https) variant paths; akamaized.net sends CORS:*. Verified primary.
        new NewsStream("DW English — Live",
            "https://dwamdstream102.akamaized.net/hls/live/2015525/dwstream102/index.m3u8", "", "world"),
        // Channel NewsAsia (CNA) — world + Asia news. CloudFront media playlist, https, CORS:*. Fallback.
        new NewsStream("CNA — Live",
            "https://d2e1asnsl7br7b.cloudfront.net/7782e205e72f43aeb4a48ec97f66ebbe/index_4.m3u8", "", "asia"),
    };

    /// <summary>
    /// Picks the best single live news stream for a topic/query (keyword routed); falls back to the first
    /// (world) stream. Returns null only if the catalog is empty. Prefer <see cref="SourcesByTopic"/> for the
    /// board video, which returns the full fallback chain.
    /// </summary>
    public static NewsStream? PickByTopic(string? topic)
    {
        if (NewsStreams.Count == 0) return null;
        string t = (topic ?? "").ToLowerInvariant();

        // Direct topic-tag match (e.g. query/topic contains "asia").
        foreach (var s in NewsStreams)
            if (!string.IsNullOrEmpty(s.Topic) && t.Contains(s.Topic, StringComparison.Ordinal))
                return s;

        return NewsStreams[0]; // default = first (world)
    }

    /// <summary>
    /// Returns the ORDERED, de-duplicated HLS URL fallback chain for a topic: the best primary first, then
    /// every other verified stream as a fallback (hls.js advances through them if one is dead/geo-blocked).
    /// Empty only if the catalog is empty. Used for the board <c>video</c> component's <c>sources[]</c>.
    /// </summary>
    public static IReadOnlyList<string> SourcesByTopic(string? topic)
    {
        if (NewsStreams.Count == 0) return Array.Empty<string>();
        var primary = PickByTopic(topic);
        var ordered = new List<string>();
        if (primary is not null && !string.IsNullOrEmpty(primary.Hls)) ordered.Add(primary.Hls);
        foreach (var s in NewsStreams)
            if (!string.IsNullOrEmpty(s.Hls) && !ordered.Contains(s.Hls, StringComparer.Ordinal))
                ordered.Add(s.Hls);
        return ordered;
    }
}
