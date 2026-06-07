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
}
