using Axon.Core;
using SherpaOnnx;

namespace Axon.Perception;

/// <summary>
/// The always-on LOCAL wake-word listener ("hey axon") — sherpa-onnx keyword spotting over its OWN WASAPI
/// shared-mode capture. $0 and fully private: audio never leaves the machine; the paid streaming ASR starts only
/// AFTER a wake fires. Lifecycle: App constructs it ONLY when the model files exist AND EnableWakeWord is on
/// (graceful degrade otherwise); it runs while the agent is IDLE and is <see cref="Pause"/>d the moment a
/// session/announce starts (no echo cancellation exists — Axon's own voice saying "Axon" must never self-trigger)
/// and <see cref="Resume"/>d on return to Idle. Pause fully releases the mic (the honest Win11 mic-indicator
/// signal) and a volatile feeding gate + stream reset ensure pre-pause buffered audio can't produce a stale spot.
/// All public entry points are thread-safe — Pause/Resume arrive from thread-pool StateChanged threads.
/// </summary>
public sealed class WakeWordService : IDisposable
{
    // TWO locks, never held together with a device call (the deadlock we shipped once and fixed):
    //  - _lifecycle serializes Resume/Pause/Dispose (they start/stop the WASAPI device). It must NEVER be
    //    taken by the capture callback — NAudio's Stop/Dispose WAITS for the in-flight callback to return,
    //    so a callback blocked on this lock freezes the stopper (the UI thread) and itself forever.
    //  - _engine serializes spotter/stream access (the capture callback's decode vs Resume's stream swap).
    //    Nothing holding _engine ever touches the audio device.
    private readonly object _lifecycle = new();
    private readonly object _engine = new();
    // Always-on: quiet logging (no chunk spam) AND never a Bluetooth mic — holding a BT headset's mic open
    // locks it into low-quality HFP and ruins the user's music. Sessions still use the headset mic.
    private readonly AudioCaptureService _audio = new(quietLogging: true, preferNonBluetooth: true);
    private readonly KeywordSpotter _spotter;
    private OnlineStream _stream;
    private volatile bool _feeding;
    private volatile bool _disposed;

    /// <summary>Raised (on the detector/capture thread) with the matched keyword when the wake word fires.</summary>
    public event Action<string>? WakeWordDetected;

    /// <summary>Default model location: %APPDATA%\Axon\models\kws.</summary>
    public static string DefaultModelDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Axon", "models", "kws");

    /// <summary>True when every file the engine needs is present (the App's construction gate).</summary>
    public static bool IsModelAvailable(string? modelDir = null)
    {
        string dir = modelDir ?? DefaultModelDir;
        return Directory.Exists(dir)
            && FindOne(dir, "encoder-*.int8.onnx") is not null
            && FindOne(dir, "decoder-*.onnx") is not null
            && FindOne(dir, "joiner-*.onnx") is not null
            && File.Exists(Path.Combine(dir, "tokens.txt"))
            && File.Exists(Path.Combine(dir, "keywords-axon.txt"));
    }

    public WakeWordService(string? modelDir = null)
    {
        string dir = modelDir ?? DefaultModelDir;
        if (!IsModelAvailable(dir))
            throw new FileNotFoundException($"wake-word model files missing under {dir}");

        // PRE-VALIDATE the keywords file in MANAGED code: the native engine ABORTS THE PROCESS on an unknown
        // token (a corrupted/mis-encoded file killed the whole app at startup once) — it must degrade to
        // "wake word unavailable" instead. Every space-separated field that isn't a :boost/#threshold/@label
        // annotation must be a token the model knows.
        ValidateKeywordsFile(Path.Combine(dir, "keywords-axon.txt"), Path.Combine(dir, "tokens.txt"));

        // int8 variants where available — lower CPU for an always-on loop, accuracy is ample for spotting.
        var config = new KeywordSpotterConfig();
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Transducer.Encoder = FindOne(dir, "encoder-*.int8.onnx")!;
        config.ModelConfig.Transducer.Decoder = FindOne(dir, "decoder-*.int8.onnx") ?? FindOne(dir, "decoder-*.onnx")!;
        config.ModelConfig.Transducer.Joiner = FindOne(dir, "joiner-*.int8.onnx") ?? FindOne(dir, "joiner-*.onnx")!;
        config.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        config.ModelConfig.NumThreads = 1;
        config.ModelConfig.Provider = "cpu";
        config.KeywordsFile = Path.Combine(dir, "keywords-axon.txt");

        _spotter = new KeywordSpotter(config);
        _stream = _spotter.CreateStream();
        _audio.AudioChunkAvailable += OnChunk;
        Logger.Log("[Wake] keyword spotter initialized (sherpa-onnx, local)");
    }

    /// <summary>Starts (or resumes) always-on listening. Idempotent; safe from any thread.</summary>
    public void Resume()
    {
        lock (_lifecycle)
        {
            if (_disposed || _feeding) return;
            // A fresh stream on every resume: pre-pause audio buffered inside the decoder must never produce
            // a stale spot the moment we come back.
            lock (_engine)
            {
                try { _stream.Dispose(); } catch { }
                _stream = _spotter.CreateStream();
            }
            _audio.Start();
            _feeding = true;
            Logger.Log("[Wake] listening for the wake word");
        }
    }

    /// <summary>Stops listening and fully releases the mic (Win11's indicator clears). Idempotent; any thread.</summary>
    public void Pause()
    {
        lock (_lifecycle)
        {
            if (_disposed || !_feeding) return;
            _feeding = false; // the capture callback bails instantly (volatile) — nothing below waits on it
            // Safe OUTSIDE _engine: Stop/Dispose only waits for an in-flight callback to RETURN, and the
            // callback never takes _lifecycle — so it always returns promptly.
            _audio.Stop();
            Logger.Log("[Wake] paused (mic released)");
        }
    }

    /// <summary>True while the wake loop is live (for the tray checkmark).</summary>
    public bool IsListening => _feeding;

    /// <summary>
    /// Hops the always-on mic onto the CURRENT default communications device (a headset just connected /
    /// disconnected). A plain Pause+Resume: the capture re-resolves the device on Start, and Resume's fresh
    /// spotter stream drops any half-heard audio from the old mic. No-op while not listening (a paused wake
    /// loop picks the new device up naturally on its next Resume). Safe from any thread.
    /// </summary>
    public void OnDefaultDeviceChanged()
    {
        lock (_lifecycle)
        {
            if (_disposed || !_feeding) return;
        }
        Logger.Log("[Wake] default mic changed — re-binding the wake listener");
        Pause();
        Resume();
    }

    // Runs on the NAudio capture thread. RULES: never take _lifecycle here, never touch the audio device here
    // (Stop from inside the device's own callback deadlocks NAudio). The volatile gate makes a concurrent
    // Pause take effect immediately; _engine only serializes the decode against Resume's stream swap.
    private void OnChunk(byte[] pcm16)
    {
        if (!_feeding || _disposed) return;
        float[] samples = Pcm16ToFloat(pcm16);

        string keyword = "";
        lock (_engine)
        {
            if (!_feeding || _disposed) return;
            try
            {
                _stream.AcceptWaveform(16000, samples);
                while (_spotter.IsReady(_stream))
                {
                    _spotter.Decode(_stream);
                    var result = _spotter.GetResult(_stream);
                    if (!string.IsNullOrEmpty(result.Keyword))
                    {
                        keyword = result.Keyword;
                        _spotter.Reset(_stream);
                        // Stop FEEDING instantly (closes the double-fire window). The DEVICE keeps running
                        // for a beat — the session's State change drives the real Pause from a safe thread;
                        // stopping the device from its own callback is the self-deadlock we must never repeat.
                        _feeding = false;
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"[Wake] decode failed (listening continues next chunk): {ex.Message}");
            }
        }

        if (keyword.Length > 0)
        {
            Logger.Log($"[Wake] WAKE WORD detected: {keyword}");
            try { WakeWordDetected?.Invoke(keyword); }
            catch (Exception ex) { Logger.Error($"[Wake] handler failed: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Throws (managed, catchable) when the keywords file contains a token the model doesn't know — the guard
    /// that keeps a bad file from reaching the native engine, which would abort the process. Internal for tests.
    /// </summary>
    internal static void ValidateKeywordsFile(string keywordsPath, string tokensPath)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in File.ReadAllLines(tokensPath))
        {
            int sp = line.IndexOf(' ');
            known.Add(sp > 0 ? line[..sp] : line.Trim());
        }

        foreach (string raw in File.ReadAllLines(keywordsPath))
        {
            string line = raw.Trim().TrimStart('﻿'); // a BOM would corrupt the first token
            if (line.Length == 0) continue;
            foreach (string field in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (field.StartsWith(':') || field.StartsWith('#') || field.StartsWith('@'))
                    continue; // boost / threshold / display-label annotations
                if (!known.Contains(field))
                    throw new InvalidDataException(
                        $"keywords file contains a token the model doesn't know: '{field}' " +
                        $"(check {Path.GetFileName(keywordsPath)} encoding — it must be UTF-8 without BOM)");
            }
        }
    }

    /// <summary>PURE PCM16LE → float32 [-1,1] conversion (the engine wants floats). Internal for tests.</summary>
    internal static float[] Pcm16ToFloat(byte[] pcm16)
    {
        int count = pcm16.Length / 2;
        var samples = new float[count];
        for (int i = 0; i < count; i++)
        {
            short s = (short)(pcm16[2 * i] | (pcm16[2 * i + 1] << 8));
            samples[i] = s / 32768f;
        }
        return samples;
    }

    private static string? FindOne(string dir, string pattern)
    {
        try { return Directory.EnumerateFiles(dir, pattern).FirstOrDefault(); }
        catch { return null; }
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            _feeding = false;
            _audio.AudioChunkAvailable -= OnChunk;
            try { _audio.Stop(); } catch { } // outside _engine — the callback never blocks on _lifecycle
            _audio.Dispose();
            lock (_engine)
            {
                try { _stream.Dispose(); } catch { }
                try { _spotter.Dispose(); } catch { }
            }
        }
    }
}
