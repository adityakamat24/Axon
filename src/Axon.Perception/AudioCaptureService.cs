using Axon.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Axon.Perception;

/// <summary>
/// Captures microphone audio via WASAPI and converts to PCM16 at 16kHz mono —
/// the format required by AssemblyAI WebSocket streaming.
/// </summary>
public class AudioCaptureService : Axon.Core.IAudioCapture // IAudioCapture : IDisposable
{
    private WasapiCapture? _capture;
    private readonly WaveFormat _targetFormat = new WaveFormat(16000, 16, 1);
    private readonly bool _quietLogging;

    public event Action<byte[]>? AudioChunkAvailable;
    public event Action<float>? PowerLevelChanged;
    public event Action? CaptureLost;

    private bool _running;
    private bool _formatLogged;
    private int _chunksSent;

    private readonly bool _preferNonBluetooth;

    /// <param name="quietLogging">
    /// Suppresses the per-chunk/lifecycle log lines — for the ALWAYS-ON wake-word loop, which would otherwise
    /// write a chunk line every few seconds forever. The per-session ASR capture keeps full logging.
    /// </param>
    /// <param name="preferNonBluetooth">
    /// Avoids Bluetooth microphones when ANY other active mic exists. Opening a BT headset's mic flips the whole
    /// headset from A2DP (hi-fi music) to HFP (telephony) — an ALWAYS-ON consumer holding it would keep the
    /// user's Spotify in phone-call quality forever. The wake loop sets this; the short-lived SESSION capture
    /// does not (a few seconds of HFP while actually talking is the normal, expected trade).
    /// </param>
    public AudioCaptureService(bool quietLogging = false, bool preferNonBluetooth = false)
    {
        _quietLogging = quietLogging;
        _preferNonBluetooth = preferNonBluetooth;
    }

    private MMDevice? _device;
    private string? _lastDeviceName; // log the picked mic only when it CHANGES (the wake loop restarts often)

    public void Start()
    {
        if (_running) return;
        // A prior capture that stopped UNEXPECTEDLY (CaptureLost) leaves _capture non-null and undisposed —
        // OnRecordingStopped never disposes from inside its own callback (reentrancy). Clean it up here.
        DisposeCapture();
        _running = true;
        _chunksSent = 0;
        _formatLogged = false;

        // Resolve the mic FRESH on every start, preferring the default COMMUNICATIONS device — that's the
        // role headsets/earbuds claim when they connect, and it's what a voice assistant should listen on.
        // A user wearing their headphones across the room talks into the HEADSET mic, not the laptop's.
        // Falls back: communications → console default → NAudio's own default. Each Start re-resolves, so
        // short-lived session captures pick up a just-connected headset automatically.
        _device = ResolveCaptureDevice();
        _capture = _device is not null ? new WasapiCapture(_device) : new WasapiCapture();
        _capture.DataAvailable += OnDataAvailable;
        // Surface an UNEXPECTED stop (device disconnected mid-session) so the voice loop can abort cleanly.
        _capture.RecordingStopped += OnRecordingStopped;
        _capture.StartRecording();

        string name = _device?.FriendlyName ?? "(system default)";
        if (!string.Equals(name, _lastDeviceName, StringComparison.Ordinal))
        {
            // Device identity is key diagnostics ("why doesn't it hear me?") — log it even in quiet mode,
            // but only on change so the wake loop's frequent pause/resume cycles don't spam.
            Logger.Log($"[Audio] capturing from: {name}");
            _lastDeviceName = name;
        }
        if (!_quietLogging)
            Logger.Log($"[Audio] WasapiCapture started (device format will be logged on first chunk)");
    }

    /// <summary>
    /// The default communications capture device, else the default console one, else null (NAudio default).
    /// With <see cref="_preferNonBluetooth"/>, a Bluetooth default is swapped for the first active non-BT mic
    /// (if any) so an always-on consumer never locks a headset into low-quality HFP mode.
    /// </summary>
    private MMDevice? ResolveCaptureDevice()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            MMDevice device;
            try { device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications); }
            catch { device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console); }

            if (_preferNonBluetooth && IsBluetooth(device))
            {
                // Pick a REAL physical, non-Bluetooth mic — never a virtual cable (Voicemeeter/VB-CABLE
                // enumerate as active capture devices but carry routed audio, not the room: a deaf wake word
                // or worse, a self-triggering loopback). Prefer the user's console-default mic when eligible.
                MMDevice? replacement = null;
                try
                {
                    var console = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
                    if (!IsBluetooth(console) && !IsVirtual(console)) replacement = console;
                    else console.Dispose();
                }
                catch { }
                if (replacement is null)
                {
                    foreach (MMDevice candidate in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                    {
                        if (replacement is null && !IsBluetooth(candidate) && !IsVirtual(candidate))
                            replacement = candidate;
                        else
                            candidate.Dispose();
                    }
                }
                if (replacement is not null)
                {
                    Logger.Log($"[Audio] avoiding Bluetooth mic '{device.FriendlyName}' for always-on listening " +
                               $"→ '{replacement.FriendlyName}' (keeps the headset in hi-fi A2DP mode)");
                    device.Dispose();
                    return replacement;
                }
                // No real non-BT mic exists (desktop with only a headset) — better degraded music than a deaf wake word.
            }
            return device;
        }
        catch
        {
            return null; // no enumerable device — let WasapiCapture's own default ctor try
        }
    }

    /// <summary>True for software/virtual capture endpoints (Voicemeeter, VB-CABLE, "virtual" drivers) — they
    /// carry ROUTED audio, not the room, so they must never be the wake mic. Fails safe to false.</summary>
    private static bool IsVirtual(MMDevice device)
    {
        try
        {
            string name = device.FriendlyName;
            if (name.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Stream", StringComparison.OrdinalIgnoreCase)) // streaming virtual mics (e.g. SteelSeries Sonar)
                return true;
            // Software-enumerated devices (ROOT/SWD) are virtual drivers; real mics ride HDAUDIO/USB/ACPI/etc.
            var key = new PropertyKey(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 24);
            if (device.Properties.Contains(key) && device.Properties[key].Value is string enumName)
                return enumName.Equals("ROOT", StringComparison.OrdinalIgnoreCase) ||
                       enumName.Equals("SWD", StringComparison.OrdinalIgnoreCase);
            return false;
        }
        catch { return false; }
    }

    /// <summary>True when the endpoint hangs off the Bluetooth enumerator (BTHENUM) — fails safe to false.</summary>
    private static bool IsBluetooth(MMDevice device)
    {
        try
        {
            // PKEY_Device_EnumeratorName: {A45C254E-DF1C-4EFD-8020-67D146A850E0}, 24
            var key = new PropertyKey(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 24);
            if (device.Properties.Contains(key) &&
                device.Properties[key].Value is string enumName)
                return enumName.Contains("BTH", StringComparison.OrdinalIgnoreCase);
            // Fallback heuristic when the property is unreadable.
            return device.FriendlyName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                   device.FriendlyName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;

        if (!_quietLogging)
            Logger.Log($"[Audio] Stopping. Total chunks sent to ASR: {_chunksSent}");
        _capture?.StopRecording();
        DisposeCapture();
    }

    /// <summary>Disposes the WASAPI capture + resolved device (idempotent). Never throws.</summary>
    private void DisposeCapture()
    {
        if (_capture is { } cap)
        {
            try { cap.RecordingStopped -= OnRecordingStopped; } catch { }
            try { cap.DataAvailable -= OnDataAvailable; } catch { }
            try { cap.Dispose(); } catch { }
            _capture = null;
        }
        if (_device is { } dev)
        {
            try { dev.Dispose(); } catch { }
            _device = null;
        }
    }

    /// <summary>
    /// WASAPI raised RecordingStopped. NAudio fires this on BOTH an intentional <see cref="Stop"/> and an
    /// UNEXPECTED device loss (BT headset dropped, USB mic unplugged, driver reset). <see cref="Stop"/> clears
    /// <c>_running</c> BEFORE calling StopRecording, so <c>_running</c> still set here means the capture died on
    /// its own — signal CaptureLost so the voice loop aborts the turn. We do NOT dispose the capture here
    /// (reentrant from its own callback); the next <see cref="Start"/> cleans it up.
    /// </summary>
    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (!_running) return;   // our own Stop() — nothing to report
        _running = false;
        Logger.Log($"[Audio] capture stopped unexpectedly{(e.Exception is { } ex ? $": {ex.Message}" : "")} — signaling capture-lost");
        try { CaptureLost?.Invoke(); } catch (Exception ex2) { Logger.Log($"[Audio] CaptureLost handler threw: {ex2.Message}"); }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0 || _capture == null) return;

        var srcFormat = _capture.WaveFormat;

        // Log source format once so we can diagnose conversion issues
        if (!_formatLogged)
        {
            _formatLogged = true;
            if (!_quietLogging)
                Logger.Log($"[Audio] Source format: {srcFormat.SampleRate}Hz, {srcFormat.Channels}ch, " +
                           $"{srcFormat.BitsPerSample}bit, Encoding={srcFormat.Encoding}");
        }

        // Power level for UI (handles float32 and int16)
        float rms = CalculateRms(e.Buffer, e.BytesRecorded, srcFormat);
        PowerLevelChanged?.Invoke(rms);

        // Convert to PCM16 16kHz mono
        byte[] pcm16 = ConvertToPcm16(e.Buffer, e.BytesRecorded, srcFormat);

        if (pcm16.Length > 0)
        {
            _chunksSent++;
            if (!_quietLogging && (_chunksSent <= 3 || _chunksSent % 50 == 0))
                Logger.Log($"[Audio] Chunk #{_chunksSent}: {e.BytesRecorded} src bytes → {pcm16.Length} PCM16 bytes, RMS={rms:F3}");
            AudioChunkAvailable?.Invoke(pcm16);
        }
        else
        {
            Logger.Log($"[Audio] WARNING: Chunk conversion produced 0 bytes (src={e.BytesRecorded}b, fmt={srcFormat.Encoding})");
        }
    }

    private byte[] ConvertToPcm16(byte[] inputBuffer, int bytesRecorded, WaveFormat srcFormat)
    {
        // Already correct format
        if (srcFormat.SampleRate == 16000 && srcFormat.BitsPerSample == 16 && srcFormat.Channels == 1)
        {
            var copy = new byte[bytesRecorded];
            Buffer.BlockCopy(inputBuffer, 0, copy, 0, bytesRecorded);
            return copy;
        }

        // Common WASAPI path: IEEE float32 (32-bit) at 44100 or 48000Hz, stereo or mono
        if (srcFormat.Encoding == WaveFormatEncoding.IeeeFloat && srcFormat.BitsPerSample == 32)
            return ConvertFloat32ToPcm16(inputBuffer, bytesRecorded, srcFormat.SampleRate, srcFormat.Channels);

        // PCM at wrong rate or channels — use MediaFoundation resampler
        try
        {
            using var ms = new MemoryStream(inputBuffer, 0, bytesRecorded);
            using var srcStream = new RawSourceWaveStream(ms, srcFormat);

            // Convert encoding to PCM first if needed
            WaveStream pcmStream = srcFormat.Encoding != WaveFormatEncoding.Pcm
                ? WaveFormatConversionStream.CreatePcmStream(srcStream)
                : (WaveStream)srcStream;

            using var resampler = new MediaFoundationResampler(pcmStream, _targetFormat)
            {
                ResamplerQuality = 60
            };

            using var output = new MemoryStream();
            byte[] buf = new byte[4096];
            int read;
            while ((read = resampler.Read(buf, 0, buf.Length)) > 0)
                output.Write(buf, 0, read);

            return output.ToArray();
        }
        catch (Exception ex)
        {
            Logger.Log($"[Audio] MediaFoundationResampler failed: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Manually converts IEEE float32 audio to PCM16 at 16kHz mono.
    /// No external dependencies — avoids MediaFoundation issues.
    /// </summary>
    private static byte[] ConvertFloat32ToPcm16(byte[] src, int byteCount, int srcRate, int srcChannels)
    {
        // Step 1: deinterleave to mono float samples
        int frameCount = byteCount / (4 * srcChannels); // 4 bytes per float32
        var mono = new float[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            float sum = 0;
            for (int ch = 0; ch < srcChannels; ch++)
            {
                int offset = (i * srcChannels + ch) * 4;
                sum += BitConverter.ToSingle(src, offset);
            }
            mono[i] = sum / srcChannels;
        }

        // Step 2: linear resample to 16000Hz
        double ratio = 16000.0 / srcRate;
        int outFrames = (int)(frameCount * ratio);
        var resampled = new float[outFrames];
        for (int i = 0; i < outFrames; i++)
        {
            double srcIdx = i / ratio;
            int lo = (int)srcIdx;
            int hi = Math.Min(lo + 1, frameCount - 1);
            double frac = srcIdx - lo;
            resampled[i] = (float)(mono[lo] * (1.0 - frac) + mono[hi] * frac);
        }

        // Step 3: convert float [-1,1] → int16
        var output = new byte[outFrames * 2];
        for (int i = 0; i < outFrames; i++)
        {
            short s = (short)(Math.Clamp(resampled[i], -1f, 1f) * 32767f);
            output[i * 2]     = (byte)(s & 0xFF);
            output[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return output;
    }

    private static float CalculateRms(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        double sum = 0;
        int count = 0;

        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            count = bytesRecorded / 4;
            for (int i = 0; i + 3 < bytesRecorded; i += 4)
            {
                float s = BitConverter.ToSingle(buffer, i);
                sum += s * s;
            }
        }
        else if (format.BitsPerSample == 16)
        {
            count = bytesRecorded / 2;
            for (int i = 0; i + 1 < bytesRecorded; i += 2)
            {
                double s = BitConverter.ToInt16(buffer, i) / 32768.0;
                sum += s * s;
            }
        }

        if (count == 0) return 0f;
        return Math.Clamp((float)Math.Sqrt(sum / count) * 10f, 0f, 1f);
    }

    public void Dispose() => Stop();
}
