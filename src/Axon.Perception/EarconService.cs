using NAudio.Wave;

namespace Axon.Perception;

/// <summary>The earcon vocabulary — one short, distinct sound per moment that matters.</summary>
public enum Earcon
{
    /// <summary>Push-to-talk engaged — a soft rising two-note "I'm listening".</summary>
    Listen,
    /// <summary>Final transcript landed — a quick light "heard you" blip (the instant acknowledgment).</summary>
    Ack,
    /// <summary>A reply finished naturally — a gentle settling two-note "done".</summary>
    Done,
    /// <summary>Something failed — a single low, short thud.</summary>
    Error,
    /// <summary>A background job (delegated build) completed — a small triumphant tri-tone.</summary>
    Chime,
}

/// <summary>
/// PURE earcon synthesizer — renders each <see cref="Earcon"/> to a PCM16 mono buffer at
/// <see cref="SampleRate"/> with no I/O, devices, or state, so the sound design is unit-testable byte-for-byte.
/// The voices are quiet sine blips with a fast attack and exponential-ish decay (no clicks at note edges), tuned
/// to read as system feedback rather than music. Nothing is loaded from disk: the entire sound design lives here.
/// </summary>
public static class EarconSynth
{
    public const int SampleRate = 24000; // matches the TTS pipeline's rate; arbitrary but consistent

    /// <summary>Peak amplitude (0..1) — deliberately quiet; earcons support the voice, never compete with it.</summary>
    private const double Peak = 0.26;

    /// <summary>Renders the earcon to 16-bit little-endian mono PCM at <see cref="SampleRate"/>.</summary>
    public static byte[] Render(Earcon kind) => kind switch
    {
        Earcon.Listen => Notes((523.3, 70), (784.0, 95)),                 // C5→G5 rising — attentive
        Earcon.Ack    => Notes((659.3, 55), (880.0, 70)),                 // E5→A5 quick — got it
        Earcon.Done   => Notes((880.0, 65), (659.3, 105)),                // A5→E5 settling — finished
        Earcon.Error  => Notes((196.0, 170)),                             // G3 low thud — something's off
        Earcon.Chime  => Notes((659.3, 70), (830.6, 70), (987.8, 150)),   // E5→G#5→B5 — job complete
        _             => Notes((659.3, 80)),
    };

    /// <summary>Concatenates enveloped sine notes (freq Hz, duration ms) with a small inter-note gap.</summary>
    private static byte[] Notes(params (double Freq, int Ms)[] notes)
    {
        const int gapMs = 18;
        int totalSamples = 0;
        foreach (var n in notes)
            totalSamples += SampleRate * n.Ms / 1000 + SampleRate * gapMs / 1000;

        var pcm = new byte[totalSamples * 2];
        int w = 0;
        foreach (var (freq, ms) in notes)
        {
            int count = SampleRate * ms / 1000;
            for (int i = 0; i < count; i++)
            {
                double t = (double)i / SampleRate;
                // Fast 6ms attack, then a decay that reaches ~zero by the note's end — no edge clicks.
                double attack = Math.Min(1.0, i / (SampleRate * 0.006));
                double decay = 1.0 - (double)i / count;
                double sample = Math.Sin(2 * Math.PI * freq * t) * Peak * attack * decay * decay;
                short s16 = (short)(sample * short.MaxValue);
                pcm[w++] = (byte)(s16 & 0xFF);
                pcm[w++] = (byte)((s16 >> 8) & 0xFF);
            }
            w += SampleRate * gapMs / 1000 * 2; // silent gap (buffer is zero-initialized)
        }
        return pcm;
    }
}

/// <summary>
/// Plays earcons through a small dedicated always-open output (its own <see cref="WaveOutEvent"/>, so it never
/// contends with the TTS player's device session). All five sounds are pre-rendered once at construction; a
/// <see cref="Play"/> simply clears any in-flight sound and queues the new buffer, so latency is the device
/// period (~tens of ms) — the "instant" in instant acknowledgment. Thread-safe: events arrive from audio /
/// background threads. Every failure is swallowed (sound is garnish; it must never take down the loop).
/// App constructs this ONLY when <c>AppSettings.EnableEarcons</c> is true — a null service is the off switch.
/// </summary>
public sealed class EarconService : IDisposable
{
    private readonly Dictionary<Earcon, byte[]> _sounds;
    private readonly object _gate = new();
    private WaveOutEvent? _out;
    private BufferedWaveProvider? _buffer;
    private bool _disposed;

    public EarconService()
    {
        _sounds = new Dictionary<Earcon, byte[]>();
        foreach (Earcon kind in Enum.GetValues<Earcon>())
            _sounds[kind] = EarconSynth.Render(kind);
    }

    /// <summary>Plays an earcon, replacing any earcon still sounding. Never throws.</summary>
    public void Play(Earcon kind)
    {
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                if (_out is null)
                {
                    _buffer = new BufferedWaveProvider(new WaveFormat(EarconSynth.SampleRate, 16, 1))
                    {
                        // Keep the device open between earcons (it reads silence when empty) — re-opening
                        // per play would cost ~100ms and defeat the "instant" ack.
                        ReadFully = true,
                        BufferDuration = TimeSpan.FromSeconds(2),
                    };
                    _out = new WaveOutEvent { DesiredLatency = 80, NumberOfBuffers = 2 };
                    _out.Init(_buffer);
                    _out.Volume = 0.5f;
                    _out.Play();
                }
                byte[] pcm = _sounds[kind];
                _buffer!.ClearBuffer();
                _buffer.AddSamples(pcm, 0, pcm.Length);
            }
            catch (Exception ex)
            {
                // No audio device / device lost — drop the player so a later Play can retry fresh.
                Axon.Core.Logger.Log($"[Earcon] play failed (sound skipped): {ex.Message}");
                try { _out?.Dispose(); } catch { }
                _out = null;
                _buffer = null;
            }
        }
    }

    /// <summary>Silences any earcon still sounding (barge-in / tap-to-stop kills sound feedback too).</summary>
    public void Stop()
    {
        lock (_gate)
        {
            try { _buffer?.ClearBuffer(); } catch { }
        }
    }

    /// <summary>
    /// Drops the persistent output so the NEXT earcon re-opens on the CURRENT default device — the player is
    /// otherwise pinned to whatever was default at first play, and earcons would keep sounding from the laptop
    /// speakers after headphones connect. Wired to the audio-device watcher; safe from any thread.
    /// </summary>
    public void OnDefaultDeviceChanged()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try { _out?.Dispose(); } catch { }
            _out = null;
            _buffer = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _out?.Stop(); _out?.Dispose(); } catch { }
            _out = null;
            _buffer = null;
        }
    }
}
