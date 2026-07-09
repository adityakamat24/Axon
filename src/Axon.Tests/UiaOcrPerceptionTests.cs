using System.Runtime.Versioning;
using System.Text.Json;
using Axon.Actions;
using Axon.Core;
using Axon.Perception;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of the UIA + OCR perception tools.
///
/// <list type="bullet">
///   <item><b>UIA digest format tests</b> — pure, headless (build a fake element list, run FormatDigest,
///     assert ordering / caps / dedupe / truncation marker). No UIA hardware required.</item>
///   <item><b>OCR line-clustering tests</b> — pure, headless. Verify ClusterLines groups by Y-band and
///     sorts left-to-right within each band.</item>
///   <item><b>Tool descriptor tests</b> — tier, scope, name, no-confirm mirror.
///     Matches the <c>PerceptionToolTests</c> pattern.</item>
///   <item><b>Fallback predicate tests</b> — verify the thin-digest / OCR-fallback predicate as a pure
///     function via <see cref="ReadScreenTextTool.IsThisDigestThin"/> and
///     <see cref="ReadScreenTextTool.CountUsefulChars"/>.</item>
///   <item><b>UIA live smoke test</b> — gated on <c>AXON_UIA_E2E=1</c>, skipped by default; reads the
///     test runner's own window to prove end-to-end UIA works on this machine.</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows10.0.22000.0")]
public sealed class UiaOcrPerceptionTests
{
    // ── helpers ────────────────────────────────────────────────────────────────────

    private static JsonElement Input(object obj) => JsonSerializer.SerializeToElement(obj);

    // A minimal fake ScreenshotResult (no real capture needed for descriptor / fallback tests).
    private static ScreenshotResult FakeShot() => new(
        JpegBytes: new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 },
        Base64: "/9j/2Q==",
        Label: "Fake display",
        Bounds: new PixelRect(0, 0, 1920, 1080));

    private static IReadOnlyList<ScreenshotResult> FakeCapture() => new[] { FakeShot() };

    // ── UIA: digest format (pure) ─────────────────────────────────────────────────

    [Fact]
    public void FormatDigest_EmitsWindowTitle_ThenElements()
    {
        var elements = new[]
        {
            new UiaReaderService.ElementEntry("button", "Save", null, 1, null),
            new UiaReaderService.ElementEntry("edit",   "Search", "hello world", 1, null),
        };

        string digest = UiaReaderService.FormatDigest("Notepad", elements, maxChars: 6000);

        Assert.StartsWith("Window: Notepad", digest);
        Assert.Contains("[button] Save", digest);
        Assert.Contains("[edit \"Search\"] hello world", digest);
    }

    [Fact]
    public void FormatDigest_EmitsSectionHeading_WhenPaneTitleChanges()
    {
        var elements = new[]
        {
            new UiaReaderService.ElementEntry("button", "OK", null, 2, "Dialog"),
            new UiaReaderService.ElementEntry("text", "Message body", null, 2, "Dialog"),
            new UiaReaderService.ElementEntry("button", "Cancel", null, 2, "Footer"),
        };

        string digest = UiaReaderService.FormatDigest("Alert", elements, maxChars: 6000);

        Assert.Contains("[Dialog]", digest);
        Assert.Contains("[Footer]", digest);
    }

    [Fact]
    public void FormatDigest_DeduplicatesExactLines()
    {
        // Two elements with identical label → only one line in the digest.
        var elements = new[]
        {
            new UiaReaderService.ElementEntry("text", "Hello", null, 1, null),
            new UiaReaderService.ElementEntry("text", "Hello", null, 1, null),
            new UiaReaderService.ElementEntry("text", "World", null, 1, null),
        };

        string digest = UiaReaderService.FormatDigest("App", elements, maxChars: 6000);

        // Exactly one occurrence of "[text] Hello".
        int idx = digest.IndexOf("[text] Hello", StringComparison.Ordinal);
        Assert.NotEqual(-1, idx);
        int second = digest.IndexOf("[text] Hello", idx + 1, StringComparison.Ordinal);
        Assert.Equal(-1, second);
        Assert.Contains("[text] World", digest);
    }

    [Fact]
    public void FormatDigest_TruncatesAtMaxChars_WithMarker()
    {
        // Generate many elements to exceed a small cap.
        var elements = Enumerable
            .Range(0, 50)
            .Select(i => new UiaReaderService.ElementEntry("text", $"Line {i:D3}", null, 1, null))
            .ToArray();

        string digest = UiaReaderService.FormatDigest("App", elements, maxChars: 100);

        Assert.Contains("[… truncated]", digest);
    }

    [Fact]
    public void FormatDigest_OrdersElements_InListOrder()
    {
        // The formatter preserves the order it receives elements in — the walker provides them
        // top-to-bottom. Assert A appears before B in the digest.
        var elements = new[]
        {
            new UiaReaderService.ElementEntry("button", "Alpha", null, 1, null),
            new UiaReaderService.ElementEntry("button", "Beta",  null, 1, null),
            new UiaReaderService.ElementEntry("button", "Gamma", null, 1, null),
        };

        string digest = UiaReaderService.FormatDigest("App", elements, maxChars: 6000);

        int alphaIdx = digest.IndexOf("Alpha", StringComparison.Ordinal);
        int betaIdx  = digest.IndexOf("Beta",  StringComparison.Ordinal);
        int gammaIdx = digest.IndexOf("Gamma", StringComparison.Ordinal);
        Assert.True(alphaIdx < betaIdx);
        Assert.True(betaIdx  < gammaIdx);
    }

    [Fact]
    public void FormatDigest_SkipsBlankElements()
    {
        // Elements with null/empty label AND null/empty value produce no line.
        var elements = new[]
        {
            new UiaReaderService.ElementEntry("text", null,    null, 1, null),
            new UiaReaderService.ElementEntry("text", "",      "",   1, null),
            new UiaReaderService.ElementEntry("text", "Visible", null, 1, null),
        };

        string digest = UiaReaderService.FormatDigest("App", elements, maxChars: 6000);
        // Count "[text]" lines: only the Visible one.
        int count = digest.Split('\n')
            .Count(l => l.TrimStart().StartsWith("[text]", StringComparison.Ordinal));
        Assert.Equal(1, count);
    }

    // ── FINDING 6: password blanking is ENFORCED by the reader, not just trusted to the UIA provider ──────

    /// <summary>
    /// AutomationElement has no headless fake/seam (sealed, COM-backed, no public constructor) — per the
    /// finding's own fallback guidance, this drives the extracted pure decision directly: a password element
    /// must never have its value extracted, and a non-password element is unaffected. Red-then-green: making
    /// ShouldExtractValue always return true (ignoring isPassword) reproduces the pre-fix behavior and fails this.
    /// </summary>
    [Fact]
    public void ShouldExtractValue_FalseForPasswordElements_TrueOtherwise()
    {
        Assert.False(UiaReaderService.ShouldExtractValue(isPassword: true));
        Assert.True(UiaReaderService.ShouldExtractValue(isPassword: false));
    }

    // ── OCR: line-clustering (pure) ────────────────────────────────────────────────

    [Fact]
    public void ClusterLines_GroupsLinesWithSameYBand()
    {
        var lines = new[]
        {
            new OcrService.OcrLineEntry("Left",   YCenter: 10.0, XLeft: 5.0),
            new OcrService.OcrLineEntry("Right",  YCenter: 12.0, XLeft: 200.0),
            new OcrService.OcrLineEntry("Below",  YCenter: 50.0, XLeft: 10.0),
        };

        var clusters = OcrService.ClusterLines(lines, yThreshold: 8.0);

        // First two are within 8px of each other → same cluster.
        Assert.Equal(2, clusters.Count);
        Assert.Equal(2, clusters[0].Count);
        Assert.Single(clusters[1]);
    }

    [Fact]
    public void ClusterLines_SortsWithinCluster_LeftToRight()
    {
        var lines = new[]
        {
            new OcrService.OcrLineEntry("C", YCenter: 10.0, XLeft: 300.0),
            new OcrService.OcrLineEntry("A", YCenter: 10.0, XLeft: 10.0),
            new OcrService.OcrLineEntry("B", YCenter: 10.0, XLeft: 150.0),
        };

        var clusters = OcrService.ClusterLines(lines, yThreshold: 8.0);

        Assert.Single(clusters);
        Assert.Equal("A", clusters[0][0].Text);
        Assert.Equal("B", clusters[0][1].Text);
        Assert.Equal("C", clusters[0][2].Text);
    }

    [Fact]
    public void ClusterLines_ReturnsEmpty_ForEmptyInput()
    {
        var clusters = OcrService.ClusterLines(Array.Empty<OcrService.OcrLineEntry>(), 8.0);
        Assert.Empty(clusters);
    }

    [Fact]
    public void ClusterLines_EachLine_InItsOwnCluster_WhenWellSeparated()
    {
        var lines = new[]
        {
            new OcrService.OcrLineEntry("Row1", YCenter: 0.0,   XLeft: 0.0),
            new OcrService.OcrLineEntry("Row2", YCenter: 30.0,  XLeft: 0.0),
            new OcrService.OcrLineEntry("Row3", YCenter: 60.0,  XLeft: 0.0),
        };

        var clusters = OcrService.ClusterLines(lines, yThreshold: 8.0);
        Assert.Equal(3, clusters.Count);
    }

    // ── Tools: descriptor tier / scope / name / no-confirm ────────────────────────

    [Fact]
    public void ReadScreenTextTool_Descriptor_IsReadOnlyPerception_Untrusted_NoConfirm()
    {
        var tool = new ReadScreenTextTool(
            new UiaReaderService(),
            new OcrService(),
            FakeCapture);

        Assert.Equal("read_screen_text", tool.Descriptor.Name);
        Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
        Assert.True(tool.Descriptor.Scope.TouchesUntrustedContent);
        Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
        Assert.False(tool.Descriptor.Scope.IsDangerous);
    }

    [Fact]
    public void ReadWindowTextTool_Descriptor_IsReadOnlyPerception_Untrusted_NoConfirm()
    {
        var tool = new ReadWindowTextTool(
            new UiaReaderService(),
            new OcrService(),
            FakeCapture);

        Assert.Equal("read_window_text", tool.Descriptor.Name);
        Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
        Assert.True(tool.Descriptor.Scope.TouchesUntrustedContent);
        Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
        Assert.False(tool.Descriptor.Scope.IsDangerous);
    }

    [Fact]
    public void ReadScreenTextTool_RegistersClean_InCapabilityEnforcer()
    {
        var enforcer = new CapabilityEnforcer();
        var tool     = new ReadScreenTextTool(new UiaReaderService(), new OcrService(), FakeCapture);

        // Should not throw (scope is consistent with ReadOnlyPerception).
        enforcer.EnsureScopeConsistent(tool.Descriptor);
    }

    [Fact]
    public void ReadWindowTextTool_RegistersClean_InCapabilityEnforcer()
    {
        var enforcer = new CapabilityEnforcer();
        var tool     = new ReadWindowTextTool(new UiaReaderService(), new OcrService(), FakeCapture);
        enforcer.EnsureScopeConsistent(tool.Descriptor);
    }

    // ── Fallback predicate (pure) ──────────────────────────────────────────────────

    [Fact]
    public void IsThisDigestThin_ReturnsFalse_ForSubstantialDigest()
    {
        // Build a digest with plenty of content.
        var elements = Enumerable
            .Range(0, 30)
            .Select(i => new UiaReaderService.ElementEntry("text", $"Some meaningful line {i}", null, 1, null))
            .ToList();
        string digest = UiaReaderService.FormatDigest("App", elements, 6000);

        Assert.False(ReadScreenTextTool.IsThisDigestThin(digest));
    }

    [Fact]
    public void IsThisDigestThin_ReturnsTrue_ForOnlyHeaderLine()
    {
        // Only the window header — no content elements.
        string digest = UiaReaderService.FormatDigest("App", Array.Empty<UiaReaderService.ElementEntry>(), 6000);
        Assert.True(ReadScreenTextTool.IsThisDigestThin(digest));
    }

    [Fact]
    public void IsThisDigestThin_ReturnsTrue_ForUiaErrorMessage()
    {
        // UIA returned a short error string.
        Assert.True(ReadScreenTextTool.IsThisDigestThin("UIA: no foreground window found."));
    }

    [Fact]
    public void CountUsefulChars_ExcludesWindowHeader_AndSectionHeadings()
    {
        string digest = "Window: My App\n[PaneName]\n[button] OK\n[text] Hello\n";
        int useful = ReadScreenTextTool.CountUsefulChars(digest);

        // Header "Window: My App" excluded.
        // Section heading "[PaneName]" (brackets with no "] " inside) excluded.
        // "[button] OK" = 11 chars; "[text] Hello" = 12 chars → 23.
        Assert.Equal(23, useful);
    }

    [Fact]
    public void IsThisDigestThin_ReturnsFalse_Above200Chars()
    {
        // Construct a digest with exactly 201+ useful chars.
        string longLine = new string('x', 210);
        string digest   = $"Window: App\n[button] {longLine}\n";

        Assert.False(ReadScreenTextTool.IsThisDigestThin(digest));
    }

    [Fact]
    public void IsThisDigestThin_ReturnsTrue_Below200Chars()
    {
        string shortLine = new string('x', 50);
        string digest    = $"Window: App\n[button] {shortLine}\n";

        Assert.True(ReadScreenTextTool.IsThisDigestThin(digest));
    }

    // ── look_at_screen description update ─────────────────────────────────────────

    [Fact]
    public void LookAtScreenTool_Description_MentionsReadScreenText_AsCheaperAlternative()
    {
        // Verify the description update steers the model toward read_screen_text for text.
        var tool = new LookAtScreenTool(() => FakeCapture());
        string desc = tool.Descriptor.Description;

        Assert.Contains("read_screen_text", desc, StringComparison.Ordinal);
        Assert.Contains("$0", desc, StringComparison.Ordinal);
    }

    // ── UIA live smoke test (skipped unless AXON_UIA_E2E=1) ───────────────────────

    [Fact]
    public async Task UiaSmoke_ReadsForegroundWindow_WhenE2EEnabled()
    {
        if (!string.Equals(
            Environment.GetEnvironmentVariable("AXON_UIA_E2E"),
            "1",
            StringComparison.OrdinalIgnoreCase))
        {
            // Skip when the env var is not set.
            return;
        }

        var uia = new UiaReaderService();
        string digest = await uia.ReadForegroundWindowAsync(maxChars: 4000);

        // Should start with the window title line (non-empty).
        Assert.StartsWith("Window:", digest, StringComparison.Ordinal);
        // Should have produced at least SOME content (test runner has its own process window).
        Assert.True(digest.Length > 20,
            $"Expected a non-trivial digest but got: {digest}");
    }
}
