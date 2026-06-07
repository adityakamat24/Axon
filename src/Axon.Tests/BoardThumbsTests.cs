using Axon.Core;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers app-side thumbnail enrichment's PURE parts: <see cref="BoardThumbs"/> (which cards want a thumb, and
/// the exact splice point) and <see cref="OgImageFetcher.ExtractOgImage"/> (the og/twitter meta parse with its
/// absolute-http(s)-only posture). The network fetch itself is capped/SSRF-pinned and live-verified.
/// </summary>
public sealed class BoardThumbsTests
{
    private static string Card(string url, string? extra = null) =>
        $"<article class=\"ax-card\">{extra}<h2 class=\"ax-headline\"><a href=\"{url}\">T</a></h2></article>";

    [Fact]
    public void ExtractCandidates_FindsBareCards_SkipsCardsWithThumbs_AndDedupes()
    {
        string html = "<div class=\"ax-grid\">" +
                      Card("https://a.com/1") +
                      Card("https://b.com/2", "<img class=\"ax-thumb\" src=\"x.jpg\">") + // already has one
                      Card("https://a.com/1") +                                            // duplicate URL
                      Card("https://c.com/3") + "</div>";

        var urls = BoardThumbs.ExtractCandidates(html);

        Assert.Equal(new[] { "https://a.com/1", "https://c.com/3" }, urls);
    }

    [Fact]
    public void ExtractCandidates_CapsAtMax_AndHandlesEmpty()
    {
        var many = string.Concat(Enumerable.Range(1, 12).Select(i => Card($"https://s.com/{i}")));
        Assert.Equal(BoardThumbs.MaxCandidates, BoardThumbs.ExtractCandidates(many).Count);
        Assert.Empty(BoardThumbs.ExtractCandidates(null));
        Assert.Empty(BoardThumbs.ExtractCandidates("<div class=\"ax-panel\">no cards</div>"));
    }

    [Fact]
    public void Inject_SplicesAfterTheCardOpenTag_OnlyForMatchedUrls()
    {
        string html = Card("https://a.com/1") + Card("https://b.com/2");
        var map = new Dictionary<string, string> { ["https://a.com/1"] = "https://img.com/photo.jpg" };

        string enriched = BoardThumbs.Inject(html, map);

        // The thumb lands immediately after the matched card's opening tag…
        Assert.Contains("<article class=\"ax-card\"><img class=\"ax-thumb\" src=\"https://img.com/photo.jpg\"", enriched);
        // …with the resilience attributes (lazy + self-removing on a dead URL)…
        Assert.Contains("onerror=\"this.remove()\"", enriched);
        // …and the unmatched card is untouched.
        Assert.Contains(Card("https://b.com/2"), enriched);

        // Empty map ⇒ unchanged input.
        Assert.Equal(html, BoardThumbs.Inject(html, new Dictionary<string, string>()));
    }

    // ── ExtractOgImage (pure meta parse) ─────────────────────────────────────────

    [Theory]
    [InlineData("<meta property=\"og:image\" content=\"https://cdn.site.com/hero.jpg\">", "https://cdn.site.com/hero.jpg")]
    [InlineData("<meta content=\"https://cdn.site.com/hero.jpg\" property=\"og:image\">", "https://cdn.site.com/hero.jpg")] // attribute order flipped
    [InlineData("<meta name=\"twitter:image\" content=\"https://x.com/t.png\">", "https://x.com/t.png")]                    // twitter fallback
    [InlineData("<META PROPERTY='og:image' CONTENT='https://up.com/i.webp'>", "https://up.com/i.webp")]                      // case + quote tolerant
    public void ExtractOgImage_ParsesMetaVariants(string html, string expected)
    {
        Assert.Equal(expected, OgImageFetcher.ExtractOgImage($"<html><head>{html}</head>"));
    }

    [Theory]
    [InlineData("<meta property=\"og:image\" content=\"/relative/img.jpg\">")]          // relative — rejected
    [InlineData("<meta property=\"og:image\" content=\"javascript:alert(1)\">")]        // scripty — rejected
    [InlineData("<meta property=\"og:image\" content=\"data:image/png;base64,xx\">")]   // data: — rejected
    [InlineData("<meta property=\"og:title\" content=\"no image here\">")]              // no image meta at all
    [InlineData("")]
    public void ExtractOgImage_RejectsNonHttpAndMissing(string html)
    {
        Assert.Null(OgImageFetcher.ExtractOgImage(html));
    }
}
