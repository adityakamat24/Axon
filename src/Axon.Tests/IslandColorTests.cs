using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of <see cref="Axon.IslandWindow.PickVibrant"/> — the PURE vibrant-colour picker that drives
/// the now-playing album-art accent (the play/pause disc + glow, progress fill, equalizer, card wash all tint to
/// its result). No window / dispatcher / WinRT; deterministic over a synthetic Bgra32 buffer. Guards the core of
/// the "tint the island toward the album's colour" feature: a colourful cover yields a saturated accent of the
/// RIGHT hue (so red covers look different from green ones — the bug the 1×1 average had), a vibrant minority pixel
/// beats a gray majority, a monochrome cover falls back to the average, and a degenerate/transparent buffer yields
/// null (→ the caller's brand-blue default).
/// </summary>
public sealed class IslandColorTests
{
    /// <summary>A Bgra32 buffer of <paramref name="count"/> identical opaque pixels (laid out B,G,R,A as the picker reads).</summary>
    private static byte[] Solid(byte r, byte g, byte b, int count = 16)
    {
        var px = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            px[i * 4 + 0] = b;
            px[i * 4 + 1] = g;
            px[i * 4 + 2] = r;
            px[i * 4 + 3] = 255;
        }
        return px;
    }

    [Fact]
    public void PickVibrant_PicksRed_FromRedCover()
    {
        var c = Axon.IslandWindow.PickVibrant(Solid(220, 24, 24));
        Assert.NotNull(c);
        Assert.True(c!.Value.R > c.Value.G && c.Value.R > c.Value.B, "red channel should dominate");
        Assert.True(c.Value.R >= 180);
    }

    [Fact]
    public void PickVibrant_PicksGreen_FromGreenCover()
    {
        var c = Axon.IslandWindow.PickVibrant(Solid(24, 200, 40));
        Assert.NotNull(c);
        Assert.True(c!.Value.G > c.Value.R && c.Value.G > c.Value.B, "green channel should dominate");
    }

    [Fact]
    public void PickVibrant_FallsBackToAverage_OnMonochromeCover()
    {
        // Pure gray → no vibrant pixel survives the saturation gate → average of the opaque pixels (≈ the gray).
        var c = Axon.IslandWindow.PickVibrant(Solid(128, 128, 128));
        Assert.NotNull(c);
        Assert.InRange(c!.Value.R, 120, 136);
        Assert.InRange(c.Value.G, 120, 136);
        Assert.InRange(c.Value.B, 120, 136);
    }

    [Fact]
    public void PickVibrant_PrefersVibrantPixel_OverGrayMajority()
    {
        // 15 gray pixels + 1 vivid orange: the lone vibrant pixel wins despite being a tiny minority (saturation
        // beats frequency) — this is what makes a mostly-neutral cover with one bold accent still read as colourful.
        var px = Solid(130, 130, 130, 16);
        px[15 * 4 + 0] = 10;   // B
        px[15 * 4 + 1] = 120;  // G
        px[15 * 4 + 2] = 240;  // R  → vivid orange
        px[15 * 4 + 3] = 255;  // A
        var c = Axon.IslandWindow.PickVibrant(px);
        Assert.NotNull(c);
        Assert.True(c!.Value.R > 200 && c.Value.B < 60, "the vivid orange pixel should win over the gray majority");
    }

    [Fact]
    public void PickVibrant_IgnoresTransparentPixels()
    {
        // Vivid red but fully transparent → ignored; nothing else opaque → null (caller falls back to brand blue).
        var px = new byte[4 * 4];
        for (int i = 0; i < 4; i++)
        {
            px[i * 4 + 2] = 230; // R
            px[i * 4 + 3] = 0;   // A = transparent
        }
        Assert.Null(Axon.IslandWindow.PickVibrant(px));
    }

    [Fact]
    public void PickVibrant_ReturnsNull_OnEmptyOrDegenerateBuffer()
    {
        Assert.Null(Axon.IslandWindow.PickVibrant(System.Array.Empty<byte>()));
        Assert.Null(Axon.IslandWindow.PickVibrant(new byte[2])); // < one pixel
    }
}
