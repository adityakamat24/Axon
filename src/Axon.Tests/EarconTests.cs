using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="EarconSynth"/> — the PURE earcon renderer (no devices, no I/O). The sound design is code,
/// so these lock its invariants: every kind renders non-empty 16-bit PCM of a sane sub-second length, distinct
/// kinds produce distinct buffers (they must be tellable apart by ear), rendering is deterministic, the peak
/// amplitude stays well below full scale (earcons are quiet garnish, never startling), and the first samples
/// ramp from silence (the attack envelope — no click at note start).
/// </summary>
public sealed class EarconTests
{
    [Theory]
    [InlineData(Earcon.Listen)]
    [InlineData(Earcon.Ack)]
    [InlineData(Earcon.Done)]
    [InlineData(Earcon.Error)]
    [InlineData(Earcon.Chime)]
    public void Render_ProducesNonEmptySubSecondPcm16(Earcon kind)
    {
        byte[] pcm = EarconSynth.Render(kind);

        Assert.True(pcm.Length > 0);
        Assert.Equal(0, pcm.Length % 2);                              // whole 16-bit samples
        int samples = pcm.Length / 2;
        Assert.InRange(samples, EarconSynth.SampleRate / 20, EarconSynth.SampleRate); // 50ms..1s
    }

    [Fact]
    public void Render_IsDeterministic_AndKindsDiffer()
    {
        Assert.Equal(EarconSynth.Render(Earcon.Ack), EarconSynth.Render(Earcon.Ack));
        Assert.NotEqual(EarconSynth.Render(Earcon.Ack), EarconSynth.Render(Earcon.Error));
        Assert.NotEqual(EarconSynth.Render(Earcon.Listen), EarconSynth.Render(Earcon.Done));
    }

    [Fact]
    public void Render_StaysQuiet_AndStartsFromSilence()
    {
        foreach (Earcon kind in System.Enum.GetValues<Earcon>())
        {
            byte[] pcm = EarconSynth.Render(kind);

            short peak = 0;
            for (int i = 0; i + 1 < pcm.Length; i += 2)
            {
                short s = (short)(pcm[i] | (pcm[i + 1] << 8));
                if (System.Math.Abs((int)s) > peak) peak = (short)System.Math.Abs((int)s);
            }
            // Quiet garnish: well under full scale (Peak 0.26 ⇒ ≤ ~8520), but audibly non-silent.
            Assert.InRange(peak, 500, short.MaxValue / 3);

            // Attack envelope: the very first sample is (near) zero — no click at note start.
            short first = (short)(pcm[0] | (pcm[1] << 8));
            Assert.InRange(System.Math.Abs((int)first), 0, 300);
        }
    }
}
