using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="CanvasGate"/> — the PURE §12-load-bearing accept/reject decision for canvas web messages
/// (click-to-ask). The invariant: a message becomes a turn ONLY when our board is the live document AND the
/// reporting source is not a web origin AND the text is sane. A hostile article page the user browsed into must
/// be rejected by EITHER condition independently (belt and braces).
/// </summary>
public sealed class CanvasGateTests
{
    [Theory]
    [InlineData(null)]            // some runtime builds report empty for NavigateToString content
    [InlineData("")]
    [InlineData("about:blank")]
    [InlineData("data:text/html;base64,abc")]
    public void Accepts_BoardMessages_FromNonWebSources(string? source)
    {
        Assert.True(CanvasGate.ShouldAccept(boardIsShown: true, source, "summarize the third article"));
    }

    [Theory]
    [InlineData("https://evil.example/article")]   // a browsed-to page must NEVER inject turns
    [InlineData("http://site.com")]
    [InlineData("https://news.com/story?x=1")]
    public void Rejects_WebOrigins_EvenIfBoardFlagIsStale(string source)
    {
        // Even with boardIsShown true (a stale/raced flag), the source condition rejects independently.
        Assert.False(CanvasGate.ShouldAccept(boardIsShown: true, source, "inject me"));
    }

    [Fact]
    public void Rejects_WhenBoardIsNotShown_RegardlessOfSource()
    {
        // The flag condition rejects independently — even a board-shaped source is refused once we've left.
        Assert.False(CanvasGate.ShouldAccept(boardIsShown: false, "about:blank", "ask"));
        Assert.False(CanvasGate.ShouldAccept(boardIsShown: false, null, "ask"));
    }

    [Fact]
    public void Rejects_EmptyAndOversizedMessages()
    {
        Assert.False(CanvasGate.ShouldAccept(true, "about:blank", null));
        Assert.False(CanvasGate.ShouldAccept(true, "about:blank", "   "));
        Assert.False(CanvasGate.ShouldAccept(true, "about:blank", new string('x', CanvasGate.MaxAskLength + 1)));
        Assert.True(CanvasGate.ShouldAccept(true, "about:blank", new string('x', CanvasGate.MaxAskLength)));
    }
}
