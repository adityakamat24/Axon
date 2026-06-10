using System.Runtime.Versioning;
using System.Text;
using Axon.Core;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Axon.Perception;

/// <summary>
/// On-device OCR using <see cref="Windows.Media.Ocr.OcrEngine"/> against bitmap data from the existing
/// <see cref="ScreenCaptureService"/>. No network, no API key, $0. Requires the net8.0-windows10.0.22000.0
/// target (WinRT types available natively).
///
/// <para>Consumes a <see cref="ScreenshotResult"/> (JPEG bytes from the screen capture seam) and returns
/// a readable text digest with rough line grouping: lines with similar Y coordinates are clustered so the
/// output reads top-to-bottom, left-to-right like the screen does.</para>
///
/// <para>The line-clustering pure function (<see cref="ClusterLines"/>) is <c>internal</c> so unit tests
/// can verify it without touching any WinRT surface.</para>
/// </summary>
[SupportedOSPlatform("windows10.0.22000.0")]
public sealed class OcrService
{
    private const int DefaultMaxChars = 6000;

    // ── public surface ────────────────────────────────────────────────────────────

    /// <summary>
    /// OCRs a captured screenshot. <paramref name="shot"/> may be null (returns a clear message).
    /// Never throws — any WinRT/engine failure returns a descriptive error string.
    /// </summary>
    public async Task<string> OcrScreenAsync(
        ScreenshotResult? shot,
        int maxChars = DefaultMaxChars,
        CancellationToken ct = default)
    {
        if (shot is null)
            return "OCR: no screenshot provided.";

        try
        {
            OcrEngine? engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine is null)
            {
                // Fallback: try explicit English.
                var enLang = new Windows.Globalization.Language("en");
                engine = OcrEngine.IsLanguageSupported(enLang)
                    ? OcrEngine.TryCreateFromLanguage(enLang)
                    : null;
            }
            if (engine is null)
                return "OCR: no OCR language pack installed. " +
                       "Install one via Settings → Time & language → Language.";

            using SoftwareBitmap bitmap = await DecodeJpegToSoftwareBitmapAsync(shot.JpegBytes, ct)
                .ConfigureAwait(false);

            OcrResult result = await engine.RecognizeAsync(bitmap).AsTask(ct).ConfigureAwait(false);
            if (result is null || result.Lines.Count == 0)
                return "OCR: no text detected.";

            var rawLines = result.Lines
                .Select(FromWinRtLine)
                .Where(l => !string.IsNullOrWhiteSpace(l.Text))
                .ToList();

            var clusters = ClusterLines(rawLines, yThreshold: 8);
            return BuildDigest(clusters, maxChars);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"OCR: recognition failed — {ex.Message}";
        }
    }

    // ── internal / testable ───────────────────────────────────────────────────────

    /// <summary>A single OCR line with its bounding-box Y centre and left edge (for clustering/ordering).</summary>
    internal readonly record struct OcrLineEntry(string Text, double YCenter, double XLeft);

    /// <summary>
    /// Pure function: groups OCR line entries by approximate vertical position (Y-band clustering)
    /// and sorts within each band by left-to-right X, so the output reads as the screen does.
    /// The <paramref name="yThreshold"/> is the maximum Y-centre distance to consider two lines
    /// on the same visual row.
    /// </summary>
    internal static List<List<OcrLineEntry>> ClusterLines(
        IReadOnlyList<OcrLineEntry> lines,
        double yThreshold = 8.0)
    {
        // Sort by Y first.
        var sorted = lines.OrderBy(l => l.YCenter).ThenBy(l => l.XLeft).ToList();
        var clusters = new List<List<OcrLineEntry>>();

        foreach (var line in sorted)
        {
            if (clusters.Count == 0 ||
                Math.Abs(line.YCenter - clusters[^1][0].YCenter) > yThreshold)
            {
                clusters.Add(new List<OcrLineEntry> { line });
            }
            else
            {
                clusters[^1].Add(line);
            }
        }

        // Sort each cluster left-to-right.
        foreach (var cluster in clusters)
            cluster.Sort((a, b) => a.XLeft.CompareTo(b.XLeft));

        return clusters;
    }

    // ── private helpers ───────────────────────────────────────────────────────────

    private static OcrLineEntry FromWinRtLine(OcrLine line)
    {
        string text = string.Join(" ", line.Words.Select(w => w.Text));
        double yCenter = 0;
        double xLeft   = 0;
        if (line.Words.Count > 0)
        {
            var r = line.Words[0].BoundingRect;
            yCenter = r.Y + r.Height / 2.0;
            xLeft   = r.X;
        }
        return new OcrLineEntry(text, yCenter, xLeft);
    }

    private static string BuildDigest(List<List<OcrLineEntry>> clusters, int maxChars)
    {
        var sb = new StringBuilder();
        foreach (var cluster in clusters)
        {
            // Join same-row pieces with two spaces to indicate horizontal spacing.
            string row = string.Join("  ", cluster.Select(l => l.Text.Trim())).Trim();
            if (string.IsNullOrWhiteSpace(row))
                continue;
            sb.AppendLine(row);
            if (sb.Length >= maxChars)
            {
                sb.AppendLine("[… truncated]");
                break;
            }
        }
        return sb.ToString();
    }

    private static async Task<SoftwareBitmap> DecodeJpegToSoftwareBitmapAsync(
        byte[] jpegBytes,
        CancellationToken ct)
    {
        using var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream.GetOutputStreamAt(0));
        writer.WriteBytes(jpegBytes);
        await writer.StoreAsync().AsTask(ct).ConfigureAwait(false);
        writer.DetachStream();

        BitmapDecoder decoder =
            await BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);

        // OcrEngine.RecognizeAsync requires Bgra8 + Premultiplied.
        SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied).AsTask(ct).ConfigureAwait(false);

        return bitmap;
    }
}
