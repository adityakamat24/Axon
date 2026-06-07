namespace Axon.Core;

/// <summary>A pixel rectangle (virtual-desktop coordinates).</summary>
public readonly record struct SnapRect(int X, int Y, int Width, int Height);

/// <summary>
/// PURE window-snap geometry — "put it on the left half / top-right quarter" as plain rect math over a
/// monitor's WORK area (excludes the taskbar). The Win32 layer feeds the work area in and applies the result
/// with SetWindowPos; this stays fully unit-testable.
/// </summary>
public static class SnapLogic
{
    public static readonly string[] Positions =
    {
        "left", "right", "top", "bottom", "maximized",
        "top_left", "top_right", "bottom_left", "bottom_right", "center",
    };

    /// <summary>Computes the target rect for a snap position inside a work area. Null = unknown position.</summary>
    public static SnapRect? Compute(string? position, SnapRect workArea)
    {
        int x = workArea.X, y = workArea.Y, w = workArea.Width, h = workArea.Height;
        int halfW = w / 2, halfH = h / 2;
        return position?.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_') switch
        {
            "left" => new SnapRect(x, y, halfW, h),
            "right" => new SnapRect(x + halfW, y, w - halfW, h),
            "top" => new SnapRect(x, y, w, halfH),
            "bottom" => new SnapRect(x, y + halfH, w, h - halfH),
            "maximized" or "maximize" or "full" => new SnapRect(x, y, w, h),
            "top_left" => new SnapRect(x, y, halfW, halfH),
            "top_right" => new SnapRect(x + halfW, y, w - halfW, halfH),
            "bottom_left" => new SnapRect(x, y + halfH, halfW, h - halfH),
            "bottom_right" => new SnapRect(x + halfW, y + halfH, w - halfW, h - halfH),
            "center" or "centre" => new SnapRect(x + w / 6, y + h / 12, w * 2 / 3, h * 5 / 6),
            _ => null,
        };
    }
}
