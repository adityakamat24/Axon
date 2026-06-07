using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the PURE brains of Pack 1 + Pack 2: <see cref="SnapLogic"/> (window-snap rect math) and
/// <see cref="DictationLogic"/> (per-app tone, clean-or-raw decision, the cleanup prompt contract).
/// </summary>
public sealed class SystemPackTests
{
    private static readonly SnapRect Work = new(0, 0, 1920, 1040); // taskbar excluded

    [Fact]
    public void SnapLogic_Halves_Quarters_AndMaximized_TileTheWorkArea()
    {
        Assert.Equal(new SnapRect(0, 0, 960, 1040), SnapLogic.Compute("left", Work));
        Assert.Equal(new SnapRect(960, 0, 960, 1040), SnapLogic.Compute("right", Work));
        Assert.Equal(new SnapRect(0, 0, 1920, 520), SnapLogic.Compute("top", Work));
        Assert.Equal(new SnapRect(0, 520, 1920, 520), SnapLogic.Compute("bottom", Work));
        Assert.Equal(new SnapRect(0, 0, 1920, 1040), SnapLogic.Compute("maximized", Work));
        Assert.Equal(new SnapRect(960, 520, 960, 520), SnapLogic.Compute("bottom_right", Work));

        // Left+right halves exactly tile the width (odd widths must not lose a pixel column).
        var odd = new SnapRect(0, 0, 1921, 1040);
        var l = SnapLogic.Compute("left", odd)!.Value;
        var r = SnapLogic.Compute("right", odd)!.Value;
        Assert.Equal(odd.Width, l.Width + r.Width);
    }

    [Fact]
    public void SnapLogic_AcceptsSpacedAndHyphenatedNames_RejectsUnknown_AndOffsetsByWorkOrigin()
    {
        Assert.Equal(SnapLogic.Compute("top_left", Work), SnapLogic.Compute("top-left", Work));
        Assert.Equal(SnapLogic.Compute("top_left", Work), SnapLogic.Compute("Top Left", Work));
        Assert.Null(SnapLogic.Compute("diagonal", Work));
        Assert.Null(SnapLogic.Compute(null, Work));

        // A second monitor's work area starts at its own origin — rects must be anchored there.
        var second = new SnapRect(1920, 0, 2560, 1400);
        Assert.Equal(new SnapRect(1920, 0, 1280, 1400), SnapLogic.Compute("left", second));
    }

    [Theory]
    [InlineData("slack", "casual")]
    [InlineData("discord", "casual")]
    [InlineData("olk", "professional")]       // new Outlook
    [InlineData("thunderbird", "professional")]
    [InlineData("code", "verbatim")]
    [InlineData("windowsterminal", "verbatim")]
    [InlineData("notepad", "neutral")]
    [InlineData(null, "neutral")]
    public void DictationLogic_ToneFor_MapsTheFocusedApp(string? process, string expected)
    {
        Assert.Equal(expected, DictationLogic.ToneFor(process));
    }

    [Fact]
    public void DictationLogic_ShouldClean_SkipsShortUtterances()
    {
        Assert.False(DictationLogic.ShouldClean(null));
        Assert.False(DictationLogic.ShouldClean("  "));
        Assert.False(DictationLogic.ShouldClean("ship it now"));            // 3 words → raw, instant
        Assert.True(DictationLogic.ShouldClean("so um basically ship it")); // 5 words → worth cleaning
    }

    [Fact]
    public void DictationLogic_CleanPrompt_CarriesToneRawAndOutputOnlyContract()
    {
        string p = DictationLogic.BuildCleanPrompt("um so the deploy is uh blocked", "casual");
        Assert.Contains("um so the deploy is uh blocked", p);
        Assert.Contains("Casual chat register", p);
        Assert.Contains("Output ONLY the cleaned text", p);
        Assert.Contains("NEVER add new content", p);

        // Verbatim (code/terminal) must demand exact identifier preservation.
        Assert.Contains("identifiers EXACTLY", DictationLogic.BuildCleanPrompt("x", "verbatim"));
    }
}
