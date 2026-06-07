using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Axon.Perception;

/// <summary>
/// Converts coordinates between coordinate spaces:
/// - Physical pixels (Win32 / screen capture)
/// - WPF device-independent units (96 DPI base)
/// - Claude Computer Use resolution (1024x768)
///
/// <para>DPI note for tier-5 (vision) clicking: <c>SendInput</c> absolute moves over the
/// virtual desktop are expressed in RAW physical pixels (they are DPI-independent — the
/// normalized 0..65535 absolute coordinate maps onto the physical virtual-screen rectangle,
/// not onto any per-monitor DIP space). So the key requirement for accurate clicking is NOT a
/// DPI conversion of the click point but GROUNDING the model against the correct monitor's
/// physical resolution. The per-monitor helpers below (<see cref="GetDpiForPoint"/>,
/// <see cref="GetDpiForMonitor"/>) exist for sizing/labelling and for picking the right
/// monitor's resolution to scale Computer-Use coordinates against
/// (<see cref="ComputerUseToPhysicalForMonitor"/>); the click point itself stays raw-pixel.</para>
/// </summary>
public static class CoordinateHelper
{
    // Claude Computer Use returns coordinates in one of these standard resolutions
    private static readonly (int w, int h)[] ComputerUseResolutions =
    [
        (1024, 768),
        (1280, 800),
        (1366, 768),
    ];

    /// <summary>
    /// Gets the DPI scale factor for the primary screen (physical pixels / WPF DIPs).
    /// </summary>
    public static double GetDpiScale()
    {
        using var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero);
        return g.DpiX / 96.0;
    }

    /// <summary>
    /// Gets the effective DPI scale (physical pixels / DIPs) for a specific monitor handle, via the
    /// shcore <c>GetDpiForMonitor</c> (MDT_EFFECTIVE_DPI). Falls back to the primary
    /// <see cref="GetDpiScale"/> if the call fails (e.g. shcore unavailable on older Windows).
    /// </summary>
    public static double GetDpiForMonitor(IntPtr hMonitor)
    {
        try
        {
            int hr = NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out _);
            if (hr == 0 && dpiX > 0)
                return dpiX / 96.0;
        }
        catch (DllNotFoundException) { /* shcore missing: fall through */ }
        catch (EntryPointNotFoundException) { /* fall through */ }

        return GetDpiScale();
    }

    /// <summary>
    /// Gets the effective DPI scale for the monitor that contains the given PHYSICAL-pixel point
    /// (<c>MonitorFromPoint</c> + <see cref="GetDpiForMonitor"/>). Uses
    /// <c>MONITOR_DEFAULTTONEAREST</c> so a point just off-screen still resolves to the closest
    /// monitor rather than the primary.
    /// </summary>
    public static double GetDpiForPoint(int physX, int physY)
    {
        IntPtr hMon = NativeMethods.MonitorFromPoint(
            new NativeMethods.POINT { X = physX, Y = physY },
            NativeMethods.MONITOR_DEFAULTTONEAREST);
        return GetDpiForMonitor(hMon);
    }

    /// <summary>
    /// Converts physical pixel coordinates (from screen capture or Win32) to
    /// WPF device-independent units, returned as (x, y) doubles.
    /// </summary>
    public static (double x, double y) PhysicalToWpf(int physX, int physY, double dpiScale)
        => (physX / dpiScale, physY / dpiScale);

    /// <summary>
    /// Converts WPF device-independent units to physical pixel coordinates.
    /// </summary>
    public static (int x, int y) WpfToPhysical(double wpfX, double wpfY, double dpiScale)
        => ((int)(wpfX * dpiScale), (int)(wpfY * dpiScale));

    /// <summary>
    /// Scales Claude Computer Use coordinates (relative to a standard resolution)
    /// to physical screen pixels, then to WPF DIPs.
    /// Returns (wpfX, wpfY).
    /// </summary>
    public static (double x, double y) ComputerUseToWpf(
        int cuX, int cuY,
        int screenWidth, int screenHeight,
        double dpiScale)
    {
        var (cuW, cuH) = DetectComputerUseResolution(screenWidth, screenHeight);

        cuX = Math.Clamp(cuX, 0, cuW - 1);
        cuY = Math.Clamp(cuY, 0, cuH - 1);

        double physX = (double)cuX / cuW * screenWidth;
        double physY = (double)cuY / cuH * screenHeight;

        return (physX / dpiScale, physY / dpiScale);
    }

    public static (int w, int h) DetectComputerUseResolution(int screenW, int screenH)
    {
        double screenRatio = (double)screenW / screenH;
        (int w, int h) best = ComputerUseResolutions[0];
        double bestDiff = double.MaxValue;

        foreach (var res in ComputerUseResolutions)
        {
            double ratio = (double)res.w / res.h;
            double diff = Math.Abs(ratio - screenRatio);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = res;
            }
        }

        return best;
    }

    /// <summary>
    /// Scales a Computer-Use coordinate (in CU display pixels) to a PHYSICAL-pixel point on a
    /// SPECIFIC target monitor of the given resolution, rather than against the primary screen as
    /// <see cref="ComputerUseToWpf"/> does. This is the tier-5 grounding path: the screenshot sent
    /// to the model was the target monitor resized to <c>cuW</c>×<c>cuH</c>
    /// (<see cref="DetectComputerUseResolution"/>), so the inverse scale uses that monitor's own
    /// width/height. The result is a raw physical-pixel point (no DPI conversion — <c>SendInput</c>
    /// absolute moves are DPI-independent), returned relative to the monitor's top-left (0,0); the
    /// caller offsets it by the monitor's virtual-desktop origin to get an absolute point.
    /// </summary>
    public static (int x, int y) ComputerUseToPhysicalForMonitor(
        int cuX, int cuY,
        int monitorWidth, int monitorHeight)
    {
        var (cuW, cuH) = DetectComputerUseResolution(monitorWidth, monitorHeight);

        cuX = Math.Clamp(cuX, 0, cuW - 1);
        cuY = Math.Clamp(cuY, 0, cuH - 1);

        int physX = (int)((double)cuX / cuW * monitorWidth);
        int physY = (int)((double)cuY / cuH * monitorHeight);
        return (physX, physY);
    }

    // ── P/Invoke: per-monitor DPI (shcore) ──────────────────────────────────────────
    private static class NativeMethods
    {
        public const int MDT_EFFECTIVE_DPI = 0;
        public const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    }
}
