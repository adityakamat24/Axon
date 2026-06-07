using System.Runtime.Versioning;
using Axon.Core;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Offline coverage of <see cref="ScreenCaptureService"/> — the M5.0 WGC capture engine behind the
/// UNCHANGED public contract. These assertions hold whether the modern Windows.Graphics.Capture path or
/// the legacy GDI fallback served the bytes, so the suite is green on a headless / no-GPU CI box too
/// (WGC self-disables via <c>GraphicsCaptureSession.IsSupported()</c> and we drop to GDI).
///
/// <para>What is validated: at least one <see cref="ScreenshotResult"/> comes back, every result is a
/// real JPEG (starts with the SOI marker 0xFF 0xD8), the Base64 round-trips back to the same bytes, the
/// pixel bounds are positive, and the cursor's monitor is reported first.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WgcCaptureTests
{
    [Fact]
    public void CaptureAll_ReturnsAtLeastOneJpegResult_FromWgcOrGdiFallback()
    {
        using var service = new ScreenCaptureService();

        List<ScreenshotResult> results = service.CaptureAll();

        // On any real Windows desktop (and on CI with the GDI fallback) there is at least one monitor.
        Assert.NotEmpty(results);

        foreach (ScreenshotResult shot in results)
        {
            // JPEG SOI marker: every result must be a real JPEG regardless of which engine produced it.
            Assert.NotNull(shot.JpegBytes);
            Assert.True(shot.JpegBytes.Length >= 2, "JPEG payload is too short to contain a SOI marker.");
            Assert.Equal(0xFF, shot.JpegBytes[0]);
            Assert.Equal(0xD8, shot.JpegBytes[1]);

            // Base64 round-trips back to the exact JPEG bytes.
            Assert.False(string.IsNullOrEmpty(shot.Base64));
            byte[] decoded = Convert.FromBase64String(shot.Base64);
            Assert.Equal(shot.JpegBytes, decoded);

            // The captured bounds describe a real, positive-area region.
            Assert.True(shot.Bounds.Width > 0, $"Non-positive width in bounds: {shot.Bounds}");
            Assert.True(shot.Bounds.Height > 0, $"Non-positive height in bounds: {shot.Bounds}");

            Assert.False(string.IsNullOrWhiteSpace(shot.Label));
        }
    }

    [Fact]
    public void CaptureAll_PutsCursorMonitorFirst()
    {
        using var service = new ScreenCaptureService();

        List<ScreenshotResult> results = service.CaptureAll();
        Assert.NotEmpty(results);

        // The first result is the cursor/primary display: its label carries the "cursor at physical pixel"
        // phrasing produced by both the WGC and GDI paths. (Only one display can hold the cursor, so on a
        // multi-monitor box exactly the first entry should match.)
        ScreenshotResult first = results[0];
        bool anyHasCursor = results.Any(r => r.Label.Contains("cursor at physical pixel"));
        if (anyHasCursor)
            Assert.Contains("cursor at physical pixel", first.Label);
    }

    [Fact]
    public void CaptureAll_IsRepeatable_AcrossWarmPoolReuse()
    {
        // Two captures on the same service exercise the per-monitor warm-pool cache (second call reuses
        // the cached WGC pool/session). Both must produce valid JPEGs.
        using var service = new ScreenCaptureService();

        List<ScreenshotResult> first = service.CaptureAll();
        List<ScreenshotResult> second = service.CaptureAll();

        Assert.NotEmpty(first);
        Assert.NotEmpty(second);
        Assert.Equal(first.Count, second.Count);

        foreach (ScreenshotResult shot in second)
        {
            Assert.True(shot.JpegBytes.Length >= 2);
            Assert.Equal(0xFF, shot.JpegBytes[0]);
            Assert.Equal(0xD8, shot.JpegBytes[1]);
        }
    }
}
