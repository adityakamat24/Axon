using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>Tests the Phase 3 screen-awareness line builder (the per-turn "[On screen: …]" hint + its privacy guards).</summary>
public sealed class ScreenContextTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildLine_NoProcess_ReturnsNull(string? process)
        => Assert.Null(ScreenContext.BuildLine(process, "anything"));

    [Theory]
    [InlineData("1password")]
    [InlineData("keepass")]
    [InlineData("bitwarden")]
    [InlineData("LastPass")]     // case-insensitive
    public void BuildLine_PasswordManagers_AreNeverReported(string process)
        => Assert.Null(ScreenContext.BuildLine(process, "Vault — my bank login"));

    [Fact]
    public void BuildLine_AxonsOwnWindow_IsNotReported()
        => Assert.Null(ScreenContext.BuildLine("axon", "Axon"));

    [Fact]
    public void BuildLine_KnownApp_WithTitle_NamesAppTitleAndPromptsRead()
    {
        string? line = ScreenContext.BuildLine("chrome", "Anthropic — Google Chrome");
        Assert.NotNull(line);
        Assert.Contains("Chrome", line);                       // friendly name
        Assert.Contains("Anthropic", line);                    // the title
        Assert.Contains("read_screen_text", line);             // tells the model to read on deixis
    }

    [Fact]
    public void BuildLine_UnknownApp_IsCapitalized()
    {
        string? line = ScreenContext.BuildLine("someapp", "Doc");
        Assert.Contains("Someapp", line!);
    }

    [Fact]
    public void BuildLine_NoTitle_ShortForm_NoReadHint()
    {
        string? line = ScreenContext.BuildLine("notepad", "");
        Assert.NotNull(line);
        Assert.Contains("Notepad", line);
        Assert.DoesNotContain("read_screen_text", line);       // nothing to read → no hint
    }

    [Fact]
    public void BuildLine_LongTitle_IsTruncated()
    {
        string longTitle = new string('x', 400);
        string? line = ScreenContext.BuildLine("code", longTitle);
        Assert.NotNull(line);
        Assert.Contains("…", line);                                  // title was elided
        Assert.DoesNotContain(new string('x', 130), line);           // the 400-char title is capped (~120)
    }
}
