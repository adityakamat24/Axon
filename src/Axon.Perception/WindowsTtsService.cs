using System.IO;
using System.Runtime.Versioning;
using Axon.Core;
using NAudio.Wave;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;

namespace Axon.Perception;

/// <summary>
/// FREE, on-device reply voice over the Windows built-in speech synthesizer
/// (<see cref="Windows.Media.SpeechSynthesis.SpeechSynthesizer"/>). No API key, no model download. Slots into the
/// same <see cref="ITtsProvider"/> fallback chain as the local Piper/Kokoro voices (mirrors
/// <c>LocalTtsService</c>'s public surface) and also exposes <see cref="IWavTts"/> so the phone companion can be
/// voiced by the same engine for $0.
///
/// <para><b>Playback.</b> <see cref="SpeechSynthesizer.SynthesizeTextToStreamAsync"/> returns a complete PCM WAV;
/// we decode it and stream it through a <see cref="BufferedWaveProvider"/> + <see cref="WaveOutEvent"/> with the
/// same lead-silence anti-clip cushion, generous buffer, and drain-to-empty backpressure as the ElevenLabs/local
/// paths, so <see cref="PlaybackStarting"/> gates the Speaking/follow-up plumbing identically and barge-in cancels
/// via the token.</para>
/// </summary>
[SupportedOSPlatform("windows10.0.10240.0")]
public sealed class WindowsTtsService : ITtsProvider, IWavTts
{
    private const int LeadSilenceMs = 240;   // anti-clip warm-up cushion (matches the local/ElevenLabs paths)
    private const int DeviceLatencyMs = 200; // WaveOutEvent.DesiredLatency

    private readonly string? _voiceName; // optional substring match against an installed voice; null = default
    private readonly SemaphoreSlim _engineGate = new(1, 1);
    private SpeechSynthesizer? _synth;
    private IWavePlayer? _player;
    private BufferedWaveProvider? _buffer;

    public event Action? PlaybackStarting;

    /// <param name="voiceName">Optional substring of an installed voice's display name (e.g. "Zira"); null = default.</param>
    public WindowsTtsService(string? voiceName = null) => _voiceName = voiceName;

    public async Task SpeakAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // Same spoken-form safety net as the primary/local voices ("GB" → "gigabytes", "%" → "percent", …).
        text = SpokenFormNormalizer.Normalize(text);

        byte[] wav = await SynthesizeWavAsync(text, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (wav.Length == 0)
            throw new Exception("Windows TTS produced no audio");

        (WaveFormat fmt, byte[] pcm) = DecodeWav(wav);
        if (pcm.Length == 0)
            throw new Exception("Windows TTS produced no audio samples");

        double seconds = pcm.Length / (double)Math.Max(1, fmt.AverageBytesPerSecond);

        _player?.Dispose();
        _player = null;
        _buffer = new BufferedWaveProvider(fmt)
        {
            // The whole clip is enqueued at once — size the buffer to hold it all, generously, with headroom.
            BufferDuration = TimeSpan.FromSeconds(seconds + (LeadSilenceMs / 1000.0) + 5),
            DiscardOnBufferOverflow = false,
            ReadFully = true, // never starve the device; completion is the drain poll below (backpressure)
        };

        int silenceBytes = fmt.AverageBytesPerSecond * LeadSilenceMs / 1000;
        silenceBytes -= silenceBytes % Math.Max(1, fmt.BlockAlign); // whole frames
        if (silenceBytes > 0) _buffer.AddSamples(new byte[silenceBytes], 0, silenceBytes);
        _buffer.AddSamples(pcm, 0, pcm.Length);

        var player = new WaveOutEvent { DesiredLatency = DeviceLatencyMs, NumberOfBuffers = 3 };
        _player = player;
        player.Init(_buffer);
        using var reg = ct.Register(() => { try { player.Stop(); } catch { /* already stopped */ } });

        PlaybackStarting?.Invoke(); // audio genuinely starts now — gates Speaking/follow-up like the other voices
        player.Play();

        try
        {
            while (!ct.IsCancellationRequested && _buffer.BufferedBytes > 0)
                await Task.Delay(20, ct).ConfigureAwait(false);
            await Task.Delay(DeviceLatencyMs + 50, ct).ConfigureAwait(false); // flush in-flight device buffers
        }
        finally
        {
            _buffer?.ClearBuffer();
            try { player.Stop(); } catch { /* already stopped */ }
        }
    }

    /// <summary>Barge-in: drop queued audio instantly and stop the device.</summary>
    public void StopPlayback()
    {
        _buffer?.ClearBuffer();
        try { _player?.Stop(); } catch { /* already stopped */ }
    }

    /// <summary>
    /// Generate-to-WAV seam for the PHONE companion (<see cref="IWavTts"/>): the Windows synthesizer already
    /// produces a self-contained PCM WAV, so this returns those bytes directly (no PC playback, no second engine).
    /// </summary>
    public async Task<byte[]> GenerateWavAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<byte>();
        text = SpokenFormNormalizer.Normalize(text);
        return await SynthesizeWavAsync(text, ct).ConfigureAwait(false);
    }

    private async Task<byte[]> SynthesizeWavAsync(string text, CancellationToken ct)
    {
        SpeechSynthesizer synth = await EnsureEngineAsync(ct).ConfigureAwait(false);
        using SpeechSynthesisStream stream =
            await synth.SynthesizeTextToStreamAsync(text).AsTask(ct).ConfigureAwait(false);
        uint size = (uint)stream.Size;
        if (size == 0) return Array.Empty<byte>();

        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync(size).AsTask(ct).ConfigureAwait(false);
        var bytes = new byte[size];
        reader.ReadBytes(bytes);
        return bytes; // a complete RIFF/WAVE (16-bit PCM) buffer
    }

    /// <summary>Decodes a WAV buffer into (format, raw PCM samples) via NAudio — PURE, no device.</summary>
    private static (WaveFormat fmt, byte[] pcm) DecodeWav(byte[] wav)
    {
        using var ms = new MemoryStream(wav);
        using var reader = new WaveFileReader(ms);
        WaveFormat fmt = reader.WaveFormat;
        using var outp = new MemoryStream();
        var buf = new byte[16384];
        int read;
        while ((read = reader.Read(buf, 0, buf.Length)) > 0)
            outp.Write(buf, 0, read);
        return (fmt, outp.ToArray());
    }

    private async Task<SpeechSynthesizer> EnsureEngineAsync(CancellationToken ct)
    {
        if (_synth is { } ready) return ready;

        await _engineGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_synth is { } raced) return raced;

            var synth = new SpeechSynthesizer();
            if (!string.IsNullOrWhiteSpace(_voiceName))
            {
                VoiceInformation? match = null;
                foreach (VoiceInformation v in SpeechSynthesizer.AllVoices)
                {
                    if (v.DisplayName?.Contains(_voiceName!, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        match = v;
                        break;
                    }
                }
                if (match is not null) synth.Voice = match;
            }
            Logger.Log($"[TTS-win] synthesizer ready (voice: {synth.Voice?.DisplayName ?? "default"})");
            _synth = synth;
            return synth;
        }
        finally
        {
            _engineGate.Release();
        }
    }

    public void Dispose()
    {
        _player?.Dispose();
        _player = null;
        _buffer = null;
        _synth?.Dispose();
        _synth = null;
        _engineGate.Dispose();
    }
}
