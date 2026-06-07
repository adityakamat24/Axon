namespace Axon.Core;

/// <summary>
/// A point in PHYSICAL screen pixels on the Windows virtual desktop (the same coordinate
/// space as <see cref="PixelRect"/> and <c>GetCursorPos</c>/<c>SendInput</c> absolute moves).
///
/// <para>This is the output coordinate space of <see cref="IVisionGroundingClient"/>: the
/// grounding model answers in Computer-Use display pixels, which the client scales back to the
/// physical resolution of the TARGET monitor before returning. Because <c>SendInput</c> absolute
/// moves over the virtual desktop are raw-pixel (DPI-independent), a <see cref="PhysicalPoint"/>
/// can be fed straight to the mouse-move path without any further DPI conversion.</para>
/// </summary>
public readonly record struct PhysicalPoint(int X, int Y);

/// <summary>
/// Locates a described on-screen element via Claude's Computer-Use grounding and returns the
/// PHYSICAL-pixel point to click (AXON_PRD.md §8 tier 5 — vision). This is the grounding seam: the
/// caller has already captured + resized the target monitor to the Computer-Use resolution
/// (<c>cuW</c>×<c>cuH</c> from <c>CoordinateHelper.DetectComputerUseResolution</c>) via
/// <c>ScreenCaptureService.CaptureResized</c>, and supplies the TARGET monitor's true physical
/// resolution so the implementation can scale the model's CU coordinate back to real pixels.
/// </summary>
public interface IVisionGroundingClient
{
    /// <summary>
    /// Asks the grounding model where <paramref name="description"/> is on
    /// <paramref name="resizedShot"/> (already at Computer-Use resolution) and returns its location
    /// as a <see cref="PhysicalPoint"/> on the TARGET monitor of size
    /// <paramref name="monitorWidth"/>×<paramref name="monitorHeight"/> physical pixels. Returns
    /// <c>null</c> when the model produced no coordinate (element not found).
    /// </summary>
    Task<PhysicalPoint?> LocateAsync(
        ScreenshotResult resizedShot,
        string description,
        int monitorWidth,
        int monitorHeight,
        CancellationToken ct = default);
}
