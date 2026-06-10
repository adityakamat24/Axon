using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="CanvasBoundsLogic"/> — the PURE remembered-bounds parse/format/clamp for the canvas window
/// (AppSettings.CanvasBounds round-trip; clamping keeps a stale position usable after monitor changes).
/// Also covers BUG 3 fix: <see cref="CanvasBoundsLogic.PlacementForShow"/> and
/// <see cref="CanvasBoundsLogic.WidgetDefaultPlacement"/>.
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

    // ── BUG 3: PlacementForShow ────────────────────────────────────────────────

    private const double WL = 0, WT = 0, WW = 1920, WH = 1080;

    [Fact]
    public void PlacementForShow_AlreadyVisible_ReturnsNull()
    {
        // Rule 1: canvas already on screen → short-circuit, no repositioning.
        var remembered = CanvasBoundsLogic.Parse(CanvasBoundsLogic.Format(100, 50, 1400, 900, false));
        var result = CanvasBoundsLogic.PlacementForShow(remembered, WL, WT, WW, WH, canvasAlreadyVisible: true);
        Assert.Null(result);
    }

    [Fact]
    public void PlacementForShow_NullRemembered_ReturnsDefaultCentered()
    {
        // Rule 2: no remembered bounds → centered default rect.
        var result = CanvasBoundsLogic.PlacementForShow(null, WL, WT, WW, WH, canvasAlreadyVisible: false);
        Assert.NotNull(result);
        var (l, t, w, h) = result!.Value;
        // Should be centered
        double expectedW = Math.Min(WW * 0.78, 1680);
        double expectedH = Math.Min(WH * 0.78, 1050);
        Assert.Equal(expectedW, w, precision: 0);
        Assert.Equal(expectedH, h, precision: 0);
        // Centered: l ≈ (WW - w) / 2
        Assert.True(Math.Abs(l - (WW - w) / 2.0) < 2, $"expected centered l≈{(WW - w) / 2}, got {l}");
        Assert.True(Math.Abs(t - (WH - h) / 2.0) < 2, $"expected centered t≈{(WH - h) / 2}, got {t}");
    }

    [Fact]
    public void PlacementForShow_SmallRememberedRect_ReturnsDefaultCentered()
    {
        // Rule 3: remembered covers < 56% of work area AREA → re-center.
        // A 420x300 window on a 1920x1080 screen covers only ~6% of area.
        var remembered = CanvasBoundsLogic.Parse(CanvasBoundsLogic.Format(0, 0, 420, 300, false));
        var result = CanvasBoundsLogic.PlacementForShow(remembered, WL, WT, WW, WH, canvasAlreadyVisible: false);
        Assert.NotNull(result);
        // Should be the default large centered rect, not 420x300
        Assert.True(result!.Value.W > 800, $"expected re-centered large width, got {result.Value.W}");
    }

    [Fact]
    public void PlacementForShow_DroppedHalfOffScreen_ReturnsDefaultCentered()
    {
        // Rule 4: dragged half off screen → re-center even if the remembered area is large.
        // Position: L=1500 on a 1920-wide screen with W=1200 → extends to x=2700 (off-screen).
        var remembered = CanvasBoundsLogic.Parse(CanvasBoundsLogic.Format(1500, 100, 1200, 800, false));
        var result = CanvasBoundsLogic.PlacementForShow(remembered, WL, WT, WW, WH, canvasAlreadyVisible: false);
        Assert.NotNull(result);
        // Clamp would have moved it, so PlacementForShow should return default centered.
        double expectedW = Math.Min(WW * 0.78, 1680);
        Assert.True(Math.Abs(result!.Value.W - expectedW) < 2,
            $"expected default width {expectedW}, got {result.Value.W}");
    }

    [Fact]
    public void PlacementForShow_SaneLargeRemembered_ReturnsRemembered()
    {
        // Rule 5: sane large remembered rect, fully inside, covers >56% of area → keep it.
        // 1400x900 on 1920x1080 = 1400*900 / (1920*1080) ≈ 60.6% → qualifies
        var remembered = CanvasBoundsLogic.Parse(CanvasBoundsLogic.Format(100, 50, 1400, 900, false));
        var result = CanvasBoundsLogic.PlacementForShow(remembered, WL, WT, WW, WH, canvasAlreadyVisible: false);
        Assert.NotNull(result);
        var (l, t, w, h) = result!.Value;
        Assert.Equal(100, l, precision: 0);
        Assert.Equal(50,  t, precision: 0);
        Assert.Equal(1400, w, precision: 0);
        Assert.Equal(900,  h, precision: 0);
    }

    [Fact]
    public void PlacementForShow_MaximizedRemembered_BehavesSanely()
    {
        // Maximized remembered: the stored rect may be the restore-bounds, which can be large.
        // Rule 5 should apply (sane restore-rect kept). The caller honors the Max flag separately.
        var remembered = CanvasBoundsLogic.Parse(CanvasBoundsLogic.Format(100, 50, 1400, 900, maximized: true));
        Assert.NotNull(remembered);
        Assert.True(remembered!.Value.Max);
        // PlacementForShow only deals with the rect, not the maximized flag.
        var result = CanvasBoundsLogic.PlacementForShow(remembered, WL, WT, WW, WH, canvasAlreadyVisible: false);
        // The restore rect (1400x900) is sane → keep it.
        Assert.NotNull(result);
        Assert.Equal(1400, result!.Value.W, precision: 0);
    }

    // ── BUG 3: WidgetDefaultPlacement ──────────────────────────────────────────

    [Fact]
    public void WidgetDefaultPlacement_FirstWidget_IsBottomRight()
    {
        var (l, t, w, h) = CanvasBoundsLogic.WidgetDefaultPlacement(WL, WT, WW, WH, stackIndex: 0);
        // Default size
        Assert.Equal(360, w, precision: 0);
        Assert.Equal(240, h, precision: 0);
        // Position: bottom-right with 24px margin
        Assert.True(Math.Abs(l - (WW - w - 24)) < 2, $"expected l≈{WW - w - 24}, got {l}");
        Assert.True(Math.Abs(t - (WH - h - 24)) < 2, $"expected t≈{WH - h - 24}, got {t}");
    }

    [Fact]
    public void WidgetDefaultPlacement_SecondWidget_IsOffsetUpward()
    {
        var (_, t0, _, h0) = CanvasBoundsLogic.WidgetDefaultPlacement(WL, WT, WW, WH, stackIndex: 0);
        var (_, t1, _, _)  = CanvasBoundsLogic.WidgetDefaultPlacement(WL, WT, WW, WH, stackIndex: 1);
        // Second widget is placed above the first by (h + 16).
        double expectedOffset = h0 + 16;
        Assert.True(Math.Abs((t0 - t1) - expectedOffset) < 2,
            $"expected t0-t1 = {expectedOffset}, got {t0 - t1}");
    }

    [Fact]
    public void WidgetDefaultPlacement_MultipleWidgets_NeverOverlap()
    {
        for (int i = 0; i < 3; i++)
        {
            var (l, t, w, h) = CanvasBoundsLogic.WidgetDefaultPlacement(WL, WT, WW, WH, stackIndex: i);
            // All fully on-screen.
            Assert.True(l >= WL, $"widget {i}: l={l} off left edge");
            Assert.True(t >= WT, $"widget {i}: t={t} off top edge");
            Assert.True(l + w <= WL + WW, $"widget {i}: right edge {l + w} off-screen");
            Assert.True(t + h <= WT + WH, $"widget {i}: bottom edge {t + h} off-screen");
        }
    }

    [Fact]
    public void WidgetDefaultPlacement_ClampedToScreenWhenStackTooTall()
    {
        // With many widgets stacked upward, top cannot go above workT.
        // Stack index 10 would be at WH - 240 - 24 - 10*(240+16) which is negative → clamped.
        var (l, t, w, h) = CanvasBoundsLogic.WidgetDefaultPlacement(WL, WT, WW, WH, stackIndex: 10);
        Assert.True(t >= WT, $"clamped widget: t={t} should be >= workT={WT}");
        Assert.True(l >= WL && l + w <= WL + WW, "clamped widget: horizontal bounds valid");
    }
}
