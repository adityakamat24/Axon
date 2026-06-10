using System.Text;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// PURE tests for <see cref="WavWriter"/> — the RIFF/WAVE container the local voices use to hand reply audio to
/// the phone. Validates the header fields a browser <c>&lt;audio&gt;</c> element reads. No model, no device.
/// </summary>
public sealed class WavWriterTests
{
    private static string Ascii(byte[] wav, int offset, int len) =>
        Encoding.ASCII.GetString(wav, offset, len);

    private static uint U32(byte[] b, int o) =>
        (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));

    private static ushort U16(byte[] b, int o) => (ushort)(b[o] | (b[o + 1] << 8));

    [Fact]
    public void Pcm16ToWav_WritesCanonicalRiffHeader()
    {
        byte[] pcm = { 1, 0, 2, 0, 3, 0, 4, 0 }; // 4 PCM16 samples
        byte[] wav = WavWriter.Pcm16ToWav(pcm, 24_000, channels: 1);

        Assert.Equal(WavWriter.HeaderBytes + pcm.Length, wav.Length);
        Assert.Equal("RIFF", Ascii(wav, 0, 4));
        Assert.Equal((uint)(36 + pcm.Length), U32(wav, 4)); // ChunkSize = 36 + data
        Assert.Equal("WAVE", Ascii(wav, 8, 4));
        Assert.Equal("fmt ", Ascii(wav, 12, 4));
        Assert.Equal(16u, U32(wav, 16));     // PCM fmt chunk size
        Assert.Equal(1, U16(wav, 20));       // AudioFormat = PCM
        Assert.Equal(1, U16(wav, 22));       // channels
        Assert.Equal(24_000u, U32(wav, 24)); // sample rate
        Assert.Equal(24_000u * 2, U32(wav, 28)); // byte rate = rate * channels * 2
        Assert.Equal(2, U16(wav, 32));       // block align = channels * 2
        Assert.Equal(16, U16(wav, 34));      // bits per sample
        Assert.Equal("data", Ascii(wav, 36, 4));
        Assert.Equal((uint)pcm.Length, U32(wav, 40)); // data length
    }

    [Fact]
    public void Pcm16ToWav_CopiesTheSamplePayloadVerbatim()
    {
        byte[] pcm = { 9, 8, 7, 6 };
        byte[] wav = WavWriter.Pcm16ToWav(pcm, 16_000);
        Assert.Equal(pcm, wav[WavWriter.HeaderBytes..]);
    }

    [Fact]
    public void Pcm16ToWav_Stereo_ComputesByteRateAndBlockAlign()
    {
        byte[] wav = WavWriter.Pcm16ToWav(new byte[8], 48_000, channels: 2);
        Assert.Equal(2, U16(wav, 22));          // channels
        Assert.Equal(48_000u * 2 * 2, U32(wav, 28)); // byte rate
        Assert.Equal(4, U16(wav, 32));          // block align = 2ch * 2 bytes
    }

    [Fact]
    public void Pcm16ToWav_EmptyPayload_StillProducesAValidHeader()
    {
        byte[] wav = WavWriter.Pcm16ToWav(System.Array.Empty<byte>(), 24_000);
        Assert.Equal(WavWriter.HeaderBytes, wav.Length);
        Assert.Equal("RIFF", Ascii(wav, 0, 4));
        Assert.Equal(0u, U32(wav, 40)); // zero data length
    }

    [Fact]
    public void Pcm16ToWav_RejectsBadArguments()
    {
        Assert.Throws<System.ArgumentNullException>(() => WavWriter.Pcm16ToWav(null!, 16_000));
        Assert.Throws<System.ArgumentOutOfRangeException>(() => WavWriter.Pcm16ToWav(new byte[2], 0));
        Assert.Throws<System.ArgumentOutOfRangeException>(() => WavWriter.Pcm16ToWav(new byte[2], 16_000, channels: 0));
    }
}
