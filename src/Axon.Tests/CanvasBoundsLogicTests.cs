using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="CanvasBoundsLogic"/> — the PURE remembered-bounds parse/format/clamp for the canvas window
/// (AppSettings.CanvasBounds round-trip; clamping keeps a stale position usable after monitor changes).
/// </summary>
public sealed class CanvasBoundsLogicTests
{
    [Fact]
    public void FormatParse_RoundTrips_IncludingMaximized()
    {
        string s = CanvasBoundsLogic.Format(120.7, 45.2, 940, 660, maximized: true);
        var b = CanvasBoundsLogic.Parse(s);

        Assert.NotNull(b);
        Assert.Equal(121, b!.Value.L); // F0 rounding
        Assert.Equal(45, b.Value.T);
        Assert.Equal(940, b.Value.W);
        Assert.Equal(660, b.Value.H);
        Assert.True(b.Value.Max);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("1,2,3")]            // wrong arity
    [InlineData("a,b,c,d,e")]        // non-numeric
    public void Parse_RejectsMalformed(string? s)
    {
        Assert.Null(CanvasBoundsLogic.Parse(s));
    }

    [Fact]
    public void Clamp_PullsOffscreenWindowsBack_AndEnforcesMinSize()
    {
        // A window remembered on a since-disconnected second monitor far to the right.
        var (l, t, w, h) = CanvasBoundsLogic.Clamp(5000, -2000, 100, 100, 0, 0, 1920, 1080);

        Assert.True(w >= CanvasBoundsLogic.MinW);
        Assert.True(h >= CanvasBoundsLogic.MinH);
        Assert.True(l <= 1920 - 120);  // ≥120px of the strip is grabbable
        Assert.True(t >= 0);
        Assert.True(t <= 1080 - 60);

        // Sane remembered bounds pass through untouched.
        var same = CanvasBoundsLogic.Clamp(100, 50, 940, 660, 0, 0, 1920, 1080);
        Assert.Equal((100d, 50d, 940d, 660d), same);
    }
}
