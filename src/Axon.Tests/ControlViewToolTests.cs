using System.Text.Json;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="ControlViewTool"/> — the benign canvas-driving tool behind "open the third one". Verifies:
/// a valid 'open' passes the exact URL to the callback; non-http(s)/missing URLs are rejected (defense-in-depth —
/// the canvas re-validates too); back/scroll actions need no URL and never carry one; unknown actions error; and
/// the descriptor registers as a benign read-only bridge (no §12 gate).
/// </summary>
public sealed class ControlViewToolTests
{
    private static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task Open_PassesExactUrl_ToTheCallback()
    {
        CanvasCommand? got = null;
        var tool = new ControlViewTool(c => got = c);

        var result = await tool.ExecuteAsync("tu_1", Input("""{"action":"open","url":"https://site.com/article?id=3"}"""));

        Assert.False(result.IsError);
        Assert.Equal("open", got!.Action);
        Assert.Equal("https://site.com/article?id=3", got.Url);
    }

    [Theory]
    [InlineData("""{"action":"open"}""")]                                  // missing url
    [InlineData("""{"action":"open","url":"notaurl"}""")]                  // relative garbage
    [InlineData("""{"action":"open","url":"file:///C:/secret.txt"}""")]    // non-http scheme
    [InlineData("""{"action":"open","url":"javascript:alert(1)"}""")]      // script scheme
    public async Task Open_RejectsNonHttpUrls(string json)
    {
        CanvasCommand? got = null;
        var tool = new ControlViewTool(c => got = c);

        var result = await tool.ExecuteAsync("tu_1", Input(json));

        Assert.True(result.IsError);
        Assert.Null(got); // the callback never fired
    }

    [Theory]
    [InlineData("back")]
    [InlineData("scroll_down")]
    [InlineData("scroll_up")]
    [InlineData("save_pdf")]
    public async Task NavigationActions_FireWithoutUrl(string action)
    {
        CanvasCommand? got = null;
        var tool = new ControlViewTool(c => got = c);

        var result = await tool.ExecuteAsync("tu_1", Input($$"""{"action":"{{action}}"}"""));

        Assert.False(result.IsError);
        Assert.Equal(action, got!.Action);
        Assert.Null(got.Url);
    }

    [Fact]
    public async Task UnknownAction_Errors()
    {
        var tool = new ControlViewTool(_ => { });
        var result = await tool.ExecuteAsync("tu_1", Input("""{"action":"explode"}"""));
        Assert.True(result.IsError);
    }

    [Fact]
    public void Descriptor_IsBenignReadOnlyBridge()
    {
        var tool = new ControlViewTool(_ => { });
        Assert.Equal("control_view", tool.Descriptor.Name);
        Assert.Equal(Axon.Core.ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
    }
}
