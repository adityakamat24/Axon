using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Axon.Core;

namespace Axon.Perception;

/// <summary>
/// Captures JPEG screenshots of all connected monitors. The capture engine is
/// Windows.Graphics.Capture (WGC) — the modern, GPU-side path — with a legacy GDI
/// (<c>CopyFromScreen</c>) fallback whenever WGC is unsupported or fails. JPEG quality 80
/// (matching macOS Clicky). The monitor where the cursor is located is returned first.
///
/// <para>The public contract is UNCHANGED: <see cref="CaptureAll"/> (cursor-monitor first),
/// <see cref="CaptureResized"/>, and the <see cref="ScreenshotResult"/> shape. Callers never
/// see which engine served the bytes.</para>
///
/// <para>ScreenshotResult/PixelRect live in Axon.Core so the record can cross into Axon.Reasoning
/// without dragging System.Drawing along; this service converts Rectangle → PixelRect here.</para>
/// </summary>
public class ScreenCaptureService : IDisposable
{
    private const long JpegQuality = 80L;

    // WGC engine is created lazily and cached (its per-monitor pools are warm). Null while WGC is
    // unsupported on this machine or has not been needed yet.
    private WgcCapture? _wgc;
    private bool _wgcUnavailable;
    private readonly object _wgcLock = new();

    public List<ScreenshotResult> CaptureAll()
    {
        Win32.GetCursorPos(out var cursorPos);

        // Preferred path: WGC. Falls back to GDI on IsSupported()==false or any WGC failure.
        if (TryCaptureAllViaWgc(cursorPos, out var wgcResults))
            return wgcResults;

        return CaptureAllViaGdi(cursorPos);
    }

    // ── WGC (preferred) ──────────────────────────────────────────────────────────

    private bool TryCaptureAllViaWgc(Win32.POINT cursorPos, out List<ScreenshotResult> results)
    {
        results = new List<ScreenshotResult>();

        WgcCapture? wgc = GetWgcOrNull();
        if (wgc is null)
            return false;

        try
        {
            var monitors = WgcCapture.EnumerateMonitors(new WgcCapture.POINTLike(cursorPos.X, cursorPos.Y));
            if (monitors.Count == 0)
                return false;

            foreach (var monitor in monitors)
            {
                WgcCapture.Frame frame = wgc.Capture(monitor);
                using Bitmap bitmap = BgraToBitmap(frame);

                string label = monitor.HasCursor
                    ? $"Display '{monitor.DeviceName}' (primary display with cursor at physical pixel ({cursorPos.X}, {cursorPos.Y}))"
                    : $"Display '{monitor.DeviceName}' (secondary display, no cursor)";

                byte[] jpeg = EncodeJpeg(bitmap);
                string base64 = Convert.ToBase64String(jpeg);
                results.Add(new ScreenshotResult(
                    jpeg, base64, label, new PixelRect(frame.X, frame.Y, frame.Width, frame.Height)));
            }

            // Only treat WGC as the winner if it actually produced a frame for at least one monitor.
            if (results.Count == 0)
                return false;

            return true;
        }
        catch (Exception ex)
        {
            // Any WGC failure → log and fall through to GDI. Drop the engine so we do not keep retrying
            // a broken device; the next CaptureAll will reattempt WGC fresh.
            LogWgcFallback(ex);
            ResetWgc();
            results = new List<ScreenshotResult>();
            return false;
        }
    }

    private WgcCapture? GetWgcOrNull()
    {
        lock (_wgcLock)
        {
            if (_wgcUnavailable)
                return null;

            if (_wgc is not null)
                return _wgc;

            if (!WgcCapture.IsSupported())
            {
                _wgcUnavailable = true;
                return null;
            }

            _wgc = new WgcCapture();
            return _wgc;
        }
    }

    private void ResetWgc()
    {
        lock (_wgcLock)
        {
            try { _wgc?.Dispose(); } catch { /* best effort */ }
            _wgc = null;
        }
    }

    /// <summary>Wraps a tightly packed BGRA frame in a 32bpp Bitmap (BGRA == Format32bppArgb byte order on Windows).</summary>
    private static Bitmap BgraToBitmap(WgcCapture.Frame frame)
    {
        var bitmap = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppArgb);
        BitmapData data = bitmap.LockBits(
            new System.Drawing.Rectangle(0, 0, frame.Width, frame.Height),
            ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = frame.Width * 4;
            for (int row = 0; row < frame.Height; row++)
            {
                IntPtr dstRow = data.Scan0 + row * data.Stride;
                Marshal.Copy(frame.Bgra, row * stride, dstRow, stride);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        return bitmap;
    }

    private static void LogWgcFallback(Exception ex)
    {
        // Keep this dependency-free (Perception has no logger): a Debug/Trace line is enough for diagnosis
        // and never disturbs the user-facing path.
        System.Diagnostics.Debug.WriteLine($"[ScreenCaptureService] WGC capture failed, falling back to GDI: {ex}");
    }

    // ── GDI (fallback) ─────────────────────────────────────────────────────────────

    private static List<ScreenshotResult> CaptureAllViaGdi(Win32.POINT cursorPos)
    {
        var results = new List<ScreenshotResult>();
        var screens = Screen.AllScreens;

        // Sort: screen containing cursor comes first
        var sorted = screens
            .OrderByDescending(s => s.Bounds.Contains(cursorPos.X, cursorPos.Y))
            .ToList();

        foreach (var screen in sorted)
        {
            var result = CaptureScreenGdi(screen, cursorPos);
            if (result != null)
                results.Add(result);
        }

        return results;
    }

    private static ScreenshotResult? CaptureScreenGdi(Screen screen, Win32.POINT cursorPos)
    {
        try
        {
            var bounds = screen.Bounds;
            using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);
            }

            bool hasCursor = bounds.Contains(cursorPos.X, cursorPos.Y);
            string label = hasCursor
                ? $"Display '{screen.DeviceName}' (primary display with cursor at physical pixel ({cursorPos.X}, {cursorPos.Y}))"
                : $"Display '{screen.DeviceName}' (secondary display, no cursor)";

            byte[] jpeg = EncodeJpeg(bitmap);
            string base64 = Convert.ToBase64String(jpeg);

            return new ScreenshotResult(jpeg, base64, label, ToPixelRect(bounds));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Captures a specific screen region and resizes it to the given dimensions.
    /// Used to produce a Computer Use-compatible screenshot at the expected CU resolution.
    /// (GDI-based: this region-grab path is unchanged — WGC captures whole monitors, not arbitrary
    /// sub-rectangles, and this method's resize step is already CPU-side.)
    /// </summary>
    public ScreenshotResult? CaptureResized(System.Drawing.Rectangle bounds, int targetWidth, int targetHeight)
    {
        try
        {
            using var fullBitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(fullBitmap))
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);

            using var resized = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(fullBitmap, 0, 0, targetWidth, targetHeight);
            }

            byte[] jpeg = EncodeJpeg(resized);
            string base64 = Convert.ToBase64String(jpeg);
            return new ScreenshotResult(jpeg, base64, $"Resized {targetWidth}x{targetHeight}", ToPixelRect(bounds));
        }
        catch
        {
            return null;
        }
    }

    private static PixelRect ToPixelRect(System.Drawing.Rectangle r) =>
        new(r.X, r.Y, r.Width, r.Height);

    private static byte[] EncodeJpeg(Bitmap bitmap)
    {
        var jpegEncoder = GetEncoder(ImageFormat.Jpeg)!;
        var encoderParams = new EncoderParameters(1);
        encoderParams.Param[0] = new EncoderParameter(
            System.Drawing.Imaging.Encoder.Quality, JpegQuality);

        using var ms = new MemoryStream();
        bitmap.Save(ms, jpegEncoder, encoderParams);
        return ms.ToArray();
    }

    private static ImageCodecInfo? GetEncoder(ImageFormat format)
    {
        return ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == format.Guid);
    }

    public void Dispose() => ResetWgc();
}
