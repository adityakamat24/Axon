using System.Globalization;

namespace Axon;

/// <summary>
/// PURE parse/format/clamp for the canvas window's remembered bounds (AppSettings.CanvasBounds,
/// "L,T,W,H,Max" in invariant culture). Clamping keeps a remembered position usable after monitor changes:
/// the window must land at a sane size with its title strip reachable on the virtual screen.
/// </summary>
internal static class CanvasBoundsLogic
{
    internal const double MinW = 420, MinH = 300;

    // BUG 3 FIX: fraction of work area coverage below which we re-center even for sane-looking bounds.
    // A remembered 420x300 window on a 1920x1080 screen covers only ~6% of area — clearly too small.
    // 56% area means the remembered window must occupy > 56% of the work area's area.
    private const double MinCoverageRatio = 0.56;

    // Maximum DIP cap for the centered default rect.
    private const double MaxDefaultW = 1680, MaxDefaultH = 1050;

    internal static string Format(double l, double t, double w, double h, bool maximized) =>
        string.Create(CultureInfo.InvariantCulture, $"{l:F0},{t:F0},{w:F0},{h:F0},{(maximized ? 1 : 0)}");

    internal static (double L, double T, double W, double H, bool Max)? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        string[] parts = s.Split(',');
        if (parts.Length != 5) return null;
        if (!double.TryParse(parts[0], NumberStyles.Number, CultureInfo.InvariantCulture, out double l) ||
            !double.TryParse(parts[1], NumberStyles.Number, CultureInfo.InvariantCulture, out double t) ||
            !double.TryParse(parts[2], NumberStyles.Number, CultureInfo.InvariantCulture, out double w) ||
            !double.TryParse(parts[3], NumberStyles.Number, CultureInfo.InvariantCulture, out double h) ||
            !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int max))
            return null;
        return (l, t, w, h, max != 0);
    }

    /// <summary>Clamps remembered bounds into the virtual screen (all DIPs): sane size, title strip on-screen.</summary>
    internal static (double L, double T, double W, double H) Clamp(
        double l, double t, double w, double h,
        double screenL, double screenT, double screenW, double screenH)
    {
        w = Math.Clamp(w, MinW, Math.Max(MinW, screenW));
        h = Math.Clamp(h, MinH, Math.Max(MinH, screenH));
        l = Math.Clamp(l, screenL - w + 120, screenL + screenW - 120); // ≥120px of the strip stays grabbable
        t = Math.Clamp(t, screenT, screenT + screenH - 60);
        return (l, t, w, h);
    }

    /// <summary>
    /// BUG 3 FIX — pure placement helper for every board show-event.
    ///
    /// Rules (in priority order):
    ///   1. canvasAlreadyVisible → keep current; return null (caller leaves window untouched).
    ///   2. remembered is null → return centered default rect.
    ///   3. remembered covers &lt; 56% of work area AREA → return centered default rect.
    ///   4. remembered is not FULLY inside work area after clamp → return centered default rect.
    ///   5. else return the remembered rect (sane large user-dragged position).
    ///
    /// Maximized remembered state: returns a remembered rect that is fully inside and large enough —
    /// the caller still honors the Max flag from <see cref="Parse"/>.
    ///
    /// All parameters and return values are in DIPs.
    /// </summary>
    /// <param name="remembered">Result of <see cref="Parse"/>; null if never dragged.</param>
    /// <param name="workL">Work area left edge (DIPs).</param>
    /// <param name="workT">Work area top edge (DIPs).</param>
    /// <param name="workW">Work area width (DIPs).</param>
    /// <param name="workH">Work area height (DIPs).</param>
    /// <param name="canvasAlreadyVisible">True when the canvas window is currently visible; short-circuit to null.</param>
    /// <returns>
    /// null when the window should be left where it is (canvasAlreadyVisible);
    /// otherwise the (L, T, W, H) rect to apply before showing.
    /// </returns>
    internal static (double L, double T, double W, double H)? PlacementForShow(
        (double L, double T, double W, double H, bool Max)? remembered,
        double workL, double workT, double workW, double workH,
        bool canvasAlreadyVisible)
    {
        // Rule 1: already on screen — do not re-position.
        if (canvasAlreadyVisible) return null;

        double workArea = workW * workH;

        // Build the default centered rect at 78% of work area, capped at MaxDefaultW x MaxDefaultH.
        double defW = Math.Min(workW * 0.78, MaxDefaultW);
        double defH = Math.Min(workH * 0.78, MaxDefaultH);
        double defL = workL + (workW - defW) / 2.0;
        double defT = workT + (workH - defH) / 2.0;
        var defaultRect = (defL, defT, defW, defH);

        // Rule 2: no remembered bounds.
        if (remembered is null) return defaultRect;

        var (rl, rt, rw, rh, _) = remembered.Value;

        // Rule 3: remembered covers < 56% of work area AREA.
        double coverage = (rw * rh) / (workArea > 0 ? workArea : 1);
        if (coverage < MinCoverageRatio) return defaultRect;

        // Rule 4: not fully inside work area (clamp would change position).
        var (cl, ct, cw, ch) = Clamp(rl, rt, rw, rh, workL, workT, workW, workH);
        bool fullyInside = Math.Abs(cl - rl) < 1 && Math.Abs(ct - rt) < 1 &&
                           Math.Abs(cw - rw) < 1 && Math.Abs(ch - rh) < 1;
        if (!fullyInside) return defaultRect;

        // Rule 5: remembered bounds are sane — use them.
        return (rl, rt, rw, rh);
    }

    /// <summary>
    /// BUG 3 FIX — deterministic first placement for a new widget window.
    ///
    /// Default: 360×240 DIP at (workRight - width - 24, workBottom - height - 24).
    /// Each additional simultaneous widget (stackIndex ≥ 1) is offset upward by (height + 16)
    /// so they stack without overlapping.  Fully clamped to work area.
    ///
    /// <paramref name="stackIndex"/> = 0 for the first widget, 1 for the second, etc.
    /// </summary>
    internal static (double L, double T, double W, double H) WidgetDefaultPlacement(
        double workL, double workT, double workW, double workH,
        int stackIndex = 0, double defaultW = 360, double defaultH = 240)
    {
        const double margin = 24, gap = 16;

        double w = Math.Min(defaultW, workW);
        double h = Math.Min(defaultH, workH);
        double l = workL + workW - w - margin;
        double t = workT + workH - h - margin - stackIndex * (h + gap);

        // Clamp fully on-screen.
        l = Math.Clamp(l, workL, workL + workW - w);
        t = Math.Clamp(t, workT, workT + workH - h);
        return (l, t, w, h);
    }
}
