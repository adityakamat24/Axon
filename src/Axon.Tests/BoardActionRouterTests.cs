using System.Text.Json;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Unit tests for <see cref="BoardActionRouter"/> — pure route allow-list, origin checks,
/// text caps, and context sanitisation. Extracted from the WPF surfaces so they run
/// without a UI thread.
/// </summary>
public sealed class BoardActionRouterTests
{
    // ── Parse ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Parse_ReturnsNull_ForBlankOrOversized()
    {
        Assert.Null(BoardActionRouter.Parse(null));
        Assert.Null(BoardActionRouter.Parse(""));
        Assert.Null(BoardActionRouter.Parse("   "));
        // > 4 KB
        Assert.Null(BoardActionRouter.Parse(new string('x', 4097)));
    }

    [Fact]
    public void Parse_ReturnsNull_ForNonJsonOrNonObject()
    {
        Assert.Null(BoardActionRouter.Parse("not json"));
        Assert.Null(BoardActionRouter.Parse("[1,2,3]"));
    }

    [Fact]
    public void Parse_ReturnsNull_WhenTypeIsNotAction()
    {
        Assert.Null(BoardActionRouter.Parse("""{"type":"ask","route":"message","text":"hi"}"""));
        Assert.Null(BoardActionRouter.Parse("""{"type":"data","bind":"x","data":{}}"""));
    }

    [Fact]
    public void Parse_ReturnsNull_ForUnknownRoute()
    {
        // "navigate" is not in the allowed set.
        Assert.Null(BoardActionRouter.Parse("""{"type":"action","route":"navigate","url":"https://x.com"}"""));
        Assert.Null(BoardActionRouter.Parse("""{"type":"action","route":"__proto__","text":"bad"}"""));
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("message")]
    [InlineData("context")]
    [InlineData("open")]
    public void Parse_AcceptsAllAllowedRoutes(string route)
    {
        var json = $$"""{ "type": "action", "route": "{{route}}", "text": "hi", "url": "https://x.com", "source": "s1" }""";
        var action = BoardActionRouter.Parse(json);
        Assert.NotNull(action);
        Assert.Equal(route, action!.Route);
    }

    [Fact]
    public void Parse_IsCaseInsensitiveOnType()
    {
        var action = BoardActionRouter.Parse("""{"type":"ACTION","route":"message","text":"hi"}""");
        Assert.NotNull(action);
    }

    [Fact]
    public void Parse_ExtractsAllFields()
    {
        const string json = """
            {
              "type": "action",
              "route": "tool",
              "source": "prices",
              "args": {"ticker": "AAPL"},
              "text": "some text",
              "url": "https://example.com"
            }
            """;
        var action = BoardActionRouter.Parse(json);
        Assert.NotNull(action);
        Assert.Equal("tool", action!.Route);
        Assert.Equal("prices", action.Source);
        Assert.Equal("some text", action.Text);
        Assert.Equal("https://example.com", action.Url);
        Assert.NotNull(action.Args);
        Assert.Equal(JsonValueKind.Object, action.Args!.Value.ValueKind);
    }

    // ── ShouldAccept ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("about:blank")]
    [InlineData("data:text/html;base64,abc")]
    public void ShouldAccept_AllowsBoardSources(string? source)
    {
        Assert.True(BoardActionRouter.ShouldAccept(boardIsShown: true, source));
    }

    [Theory]
    [InlineData("https://evil.example/")]
    [InlineData("http://site.com")]
    public void ShouldAccept_RejectsWebOrigins(string source)
    {
        Assert.False(BoardActionRouter.ShouldAccept(boardIsShown: true, source));
    }

    [Fact]
    public void ShouldAccept_RejectsWhenBoardNotShown()
    {
        Assert.False(BoardActionRouter.ShouldAccept(boardIsShown: false, null));
        Assert.False(BoardActionRouter.ShouldAccept(boardIsShown: false, "about:blank"));
    }

    // ── SanitizeMessageText ───────────────────────────────────────────────────────

    [Fact]
    public void SanitizeMessageText_ReturnsNullForEmpty()
    {
        Assert.Null(BoardActionRouter.SanitizeMessageText(null));
        Assert.Null(BoardActionRouter.SanitizeMessageText(""));
        Assert.Null(BoardActionRouter.SanitizeMessageText("   "));
    }

    [Fact]
    public void SanitizeMessageText_CapsAt500()
    {
        string over = new string('a', 600);
        string result = BoardActionRouter.SanitizeMessageText(over)!;
        Assert.NotNull(result);
        Assert.Equal(CanvasGate.MaxAskLength, result.Length);
    }

    [Fact]
    public void SanitizeMessageText_TrimsWhitespace()
    {
        string result = BoardActionRouter.SanitizeMessageText("  hello  ")!;
        Assert.Equal("hello", result);
    }

    // ── SanitizeContextText ───────────────────────────────────────────────────────

    [Fact]
    public void SanitizeContextText_ReturnsNullForEmpty()
    {
        Assert.Null(BoardActionRouter.SanitizeContextText(null));
        Assert.Null(BoardActionRouter.SanitizeContextText(""));
    }

    [Fact]
    public void SanitizeContextText_CapsAt300()
    {
        string over = new string('b', 400);
        string result = BoardActionRouter.SanitizeContextText(over)!;
        Assert.NotNull(result);
        Assert.Equal(300, result.Length);
    }

    // ── SanitizeOpenUrl ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://example.com/path")]
    [InlineData("http://192.168.1.1/page")]
    public void SanitizeOpenUrl_AcceptsHttpAndHttps(string url)
    {
        Assert.Equal(url, BoardActionRouter.SanitizeOpenUrl(url));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://server")]
    [InlineData("")]
    [InlineData("not a url")]
    public void SanitizeOpenUrl_RejectsNonHttp(string? url)
    {
        Assert.Null(BoardActionRouter.SanitizeOpenUrl(url));
    }
}
