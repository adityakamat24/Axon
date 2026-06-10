using System.IO;
using Axon.Core;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Tests the <see cref="IWavTts"/> generate-to-WAV seam the PHONE companion uses to be voiced by the FREE local
/// voices. The empty-input + no-throw paths run everywhere; the REAL synthesis tests run only when the model is
/// installed (same gating pattern as the STT real-decode test) and prove the bytes are a valid, playable WAV.
/// </summary>
public sealed class LocalWavTtsTests
{
    // ── Always-on: empty input + interface conformance ──

    [Fact]
    public async Task Piper_GenerateWav_EmptyInput_ReturnsEmpty()
    {
        var svc = new LocalTtsService(new AppSettings());
        Assert.Empty(await svc.GenerateWavAsync(""));
        Assert.Empty(await svc.GenerateWavAsync("   "));
        svc.Dispose();
    }

    [Fact]
    public async Task Kokoro_GenerateWav_EmptyInput_ReturnsEmpty()
    {
        var svc = new KokoroTtsService(new AppSettings());
        Assert.Empty(await svc.GenerateWavAsync(""));
        Assert.Empty(await svc.GenerateWavAsync("   "));
        svc.Dispose();
    }

    [Fact]
    public void BothLocalVoices_ImplementIWavTts()
    {
        Assert.IsAssignableFrom<IWavTts>(new LocalTtsService(new AppSettings()));
        Assert.IsAssignableFrom<IWavTts>(new KokoroTtsService(new AppSettings()));
    }

    // ── Gated REAL synthesis: only when the model is installed on this machine ──

    [Fact]
    public async Task Piper_GenerateWav_RealModel_ProducesPlayableWav()
    {
        // Piper model dir = %APPDATA%\Axon\tts\<LocalTtsModel>; presence sentinel = tokens.txt.
        var settings = new AppSettings();
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Axon", "tts", settings.LocalTtsModel);
        if (!File.Exists(Path.Combine(dir, "tokens.txt"))) return; // model absent — nothing to prove

        var svc = new LocalTtsService(settings);
        try
        {
            byte[] wav = await svc.GenerateWavAsync("Hello from the phone companion.");
            AssertPlayableWav(wav);
        }
        finally { svc.Dispose(); }
    }

    [Fact]
    public async Task Kokoro_GenerateWav_RealModel_ProducesPlayableWav()
    {
        if (!KokoroTtsService.IsModelInstalled(KokoroTtsService.GetModelDir())) return; // model absent

        var svc = new KokoroTtsService(new AppSettings());
        try
        {
            byte[] wav = await svc.GenerateWavAsync("Hello from the phone companion.");
            AssertPlayableWav(wav);
        }
        finally { svc.Dispose(); }
    }

    /// <summary>Asserts the bytes parse as a real 16-bit PCM WAV with a non-trivial amount of audio.</summary>
    private static void AssertPlayableWav(byte[] wav)
    {
        Assert.True(wav.Length > WavWriter.HeaderBytes + 16_000, $"expected real audio, got {wav.Length} bytes");
        using var reader = new NAudio.Wave.WaveFileReader(new MemoryStream(wav)); // throws if the header is invalid
        Assert.Equal(16, reader.WaveFormat.BitsPerSample);
        Assert.Equal(1, reader.WaveFormat.Channels);
        Assert.True(reader.WaveFormat.SampleRate >= 16_000, "voice sample rate should be >= 16 kHz");
        Assert.True(reader.TotalTime.TotalMilliseconds > 200, "expected more than 200ms of speech");
    }
}
