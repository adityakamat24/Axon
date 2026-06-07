namespace Axon.Core;

/// <summary>
/// A captured screenshot plus its metadata. Lives in Axon.Core so it can cross the
/// Perception → Reasoning boundary without forcing Axon.Reasoning to reference
/// Axon.Perception (which would pull in System.Drawing / WinForms).
/// Perception builds these from System.Drawing.Rectangle; Core stays drawing-free.
/// </summary>
public record ScreenshotResult(
    byte[] JpegBytes,      // raw JPEG data
    string Base64,         // base64-encoded JPEG for Claude API
    string Label,          // human-readable label (e.g., "Primary display — cursor here at (1234, 567)")
    PixelRect Bounds       // physical pixel bounds of the captured screen
);

/// <summary>
/// Core-defined replacement for System.Drawing.Rectangle so Axon.Core needs no
/// System.Drawing dependency. Perception converts Rectangle → PixelRect at capture time.
/// </summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height);
