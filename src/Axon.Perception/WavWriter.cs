namespace Axon.Perception;

/// <summary>
/// Wraps raw little-endian PCM16 samples in a minimal RIFF/WAVE container so the phone companion's
/// <c>&lt;audio&gt;</c> element can play offline-synthesized speech directly (the PWA plays WAV fine).
/// PURE — no I/O, no device — so it is fully unit-testable and shared by both local TTS engines.
/// </summary>
public static class WavWriter
{
    /// <summary>The 44-byte canonical RIFF header length (no extra chunks).</summary>
    public const int HeaderBytes = 44;

    /// <summary>
    /// Builds a 16-bit PCM WAV from <paramref name="pcm16"/> at <paramref name="sampleRate"/> Hz with
    /// <paramref name="channels"/> channels. <paramref name="pcm16"/> is the sample payload (already PCM16 LE).
    /// </summary>
    public static byte[] Pcm16ToWav(byte[] pcm16, int sampleRate, int channels = 1)
    {
        ArgumentNullException.ThrowIfNull(pcm16);
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));

        const short bitsPerSample = 16;
        int byteRate = sampleRate * channels * (bitsPerSample / 8);
        short blockAlign = (short)(channels * (bitsPerSample / 8));
        int dataLen = pcm16.Length;

        var wav = new byte[HeaderBytes + dataLen];
        int p = 0;

        void WriteAscii(string s) { foreach (char c in s) wav[p++] = (byte)c; }
        void WriteU32(uint v) { wav[p++] = (byte)v; wav[p++] = (byte)(v >> 8); wav[p++] = (byte)(v >> 16); wav[p++] = (byte)(v >> 24); }
        void WriteU16(ushort v) { wav[p++] = (byte)v; wav[p++] = (byte)(v >> 8); }

        WriteAscii("RIFF");
        WriteU32((uint)(36 + dataLen)); // ChunkSize = 36 + Subchunk2Size
        WriteAscii("WAVE");

        WriteAscii("fmt ");
        WriteU32(16);                   // Subchunk1Size for PCM
        WriteU16(1);                    // AudioFormat = PCM
        WriteU16((ushort)channels);
        WriteU32((uint)sampleRate);
        WriteU32((uint)byteRate);
        WriteU16((ushort)blockAlign);
        WriteU16((ushort)bitsPerSample);

        WriteAscii("data");
        WriteU32((uint)dataLen);
        Buffer.BlockCopy(pcm16, 0, wav, p, dataLen);

        return wav;
    }
}
