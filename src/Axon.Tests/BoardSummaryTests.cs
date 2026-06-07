using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="BoardSummary"/> — the PURE deixis extractor that turns the last show_view board HTML into
/// the numbered per-turn context ("open the third one" resolution). Verifies: ax-headline anchors extract in
/// order with their exact URLs; inner tags/entities are cleaned; boards without linked items (or empty html)
/// yield null (no context block); the item cap holds; and the title lands in the heading.
/// </summary>
public sealed class BoardSummaryTests
{
    private static string Card(string url, string text) =>
        $"<article class=\"ax-card\"><h2 class=\"ax-headline\"><a href=\"{url}\">{text}</a></h2></article>";

    [Fact]
    public void Extract_NumbersItemsInOrder_WithExactUrls()
    {
        string html = "<div class=\"ax-grid\">" +
                      Card("https://a.com/x", "First story") +
                      Card("https://b.com/y?id=2", "Second story") +
                      Card("https://c.com/z", "Third story") + "</div>";

        string? ctx = BoardSummary.Extract("Top News", html);

        Assert.NotNull(ctx);
        Assert.Contains("the board 'Top News'", ctx);
        Assert.Contains("1. First story — https://a.com/x", ctx);
        Assert.Contains("2. Second story — https://b.com/y?id=2", ctx);
        Assert.Contains("3. Third story — https://c.com/z", ctx);
    }

    [Fact]
    public void Extract_CleansInnerTags_AndDecodesEntities()
    {
        string html = Card("https://a.com", "Tom &amp; Jerry <em>return</em>");

        string? ctx = BoardSummary.Extract("X", html);

        Assert.NotNull(ctx);
        Assert.Contains("1. Tom & Jerry return — https://a.com", ctx);
    }

    [Fact]
    public void Extract_ReturnsNull_WhenNothingLinkable()
    {
        Assert.Null(BoardSummary.Extract("X", null));
        Assert.Null(BoardSummary.Extract("X", ""));
        Assert.Null(BoardSummary.Extract("X", "<div class=\"ax-panel\"><p>just text, no headlines</p></div>"));
    }

    [Fact]
    public void Extract_CapsAtFifteenItems()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 1; i <= 20; i++)
            sb.Append(Card($"https://site.com/{i}", $"Story {i}"));

        string? ctx = BoardSummary.Extract("Big board", sb.ToString());

        Assert.NotNull(ctx);
        Assert.Contains("15. Story 15", ctx);
        Assert.DoesNotContain("16. Story 16", ctx);
    }
}
