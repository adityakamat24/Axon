using Axon.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Axon.Perception;

/// <summary>
/// Captures the PC's SYSTEM AUDIO (what's playing out of the speakers — the other participants on a call) via
/// WASAPI loopback and converts it to PCM16 16 kHz mono — the exact format <see cref="LocalSttService"/> decodes.
/// This is the "Them" side of a fully-local meeting-notes session (workstream F2); the "Me" side is the ordinary
/// microphone <see cref="AudioCaptureService"/>. Both sit behind the same <see cref="IAudioCapture"/> seam so the
/// session state machine can be driven by fakes in tests — the REAL loopback needs a live smoke.
///
/// <para><b>Device discipline (mirrors <see cref="AudioCaptureService"/>).</b> Loopback captures the DEFAULT
/// RENDER (playback) endpoint — resolved fresh on every <see cref="Start"/> — so a headset connected mid-session
/// is picked up on the next start. The device + capture are disposed idempotently; an UNEXPECTED stop (the
/// output device vanished) fires <see cref="CaptureLost"/> so the session ends cleanly instead of hanging.</para>
///
/// <para><b>Privacy.</b> Audio never touches disk and is never logged as content — only byte lengths / chunk
/// counts appear in <c>axon.log</c>. WASAPI loopback emits data only while audio is actually playing (silence
/// produces no frames), so an idle system contributes nothing.</para>
/// </summary>
public sealed class MeetingCaptureService : IAudioCapture
{
    private readonly WaveFormat _targetFormat = new(16000, 16, 1);

    public event Action<byte[]>? AudioChunkAvailable;
    public event Action<float>? PowerLevelChanged;
    public event Action? CaptureLost;

    private WasapiLoopbackCapture? _capture;
    private MMDevice? _device;
    private bool _running;
    private bool _formatLogged;
    private long _chunksSent;

    public void Start()
    {
        if (_running) return;
        // A prior capture that stopped UNEXPECTEDLY leaves _capture non-null and undisposed (we never dispose
        // from inside its own RecordingStopped callback — reentrancy). Clean it up here on the next start.
        DisposeCapture();
        _running = true;
        _chunksSent = 0;
        _formatLogged = false;

        _device = ResolveRenderDevice();
        _capture = _device is not null ? new WasapiLoopbackCapture(_device) : new WasapiLoopbackCapture();
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;
        _capture.StartRecording();

        Logger.Log($"[MeetingAudio] system-audio loopback started (device: {_device?.FriendlyName ?? "(default render)"})");
    }

    /// <summary>The default render endpoint (multimedia role), else null so NAudio's own default ctor tries.</summary>
    private static MMDevice? ResolveRenderDevice()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            try { return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); }
            catch { return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console); }
        }
        catch
        {
            return null;
        }
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        Logger.Log($"[MeetingAudio] stopping loopback. Total chunks: {_chunksSent}");
        _capture?.StopRecording();
        DisposeCapture();
    }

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
    /// WASAPI raised RecordingStopped. As in <see cref="AudioCaptureService"/>, <see cref="Stop"/> clears
    /// <c>_running</c> BEFORE StopRecording, so <c>_running</c> still set here means the output device died on
    /// its own — signal <see cref="CaptureLost"/> so the meeting session tears down cleanly. We do NOT dispose
    /// the capture here (reentrant from its own callback); the next <see cref="Start"/> cleans it up.
    /// </summary>
    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (!_running) return;
        _running = false;
        Logger.Log($"[MeetingAudio] loopback stopped unexpectedly{(e.Exception is { } ex ? $": {ex.Message}" : "")} — signaling capture-lost");
        try { CaptureLost?.Invoke(); } catch (Exception ex2) { Logger.Log($"[MeetingAudio] CaptureLost handler threw: {ex2.Message}"); }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0 || _capture is null) return;

        WaveFormat srcFormat = _capture.WaveFormat;
        if (!_formatLogged)
        {
            _formatLogged = true;
            Logger.Log($"[MeetingAudio] loopback source format: {srcFormat.SampleRate}Hz, {srcFormat.Channels}ch, " +
                       $"{srcFormat.BitsPerSample}bit, Encoding={srcFormat.Encoding}");
        }

        float rms = CalculateRms(e.Buffer, e.BytesRecorded, srcFormat);
        PowerLevelChanged?.Invoke(rms);

        byte[] pcm16 = ConvertToPcm16(e.Buffer, e.BytesRecorded, srcFormat);
        if (pcm16.Length > 0)
        {
            _chunksSent++;
            AudioChunkAvailable?.Invoke(pcm16);
        }
    }

    // ── Format conversion (loopback is typically IEEE float32 48 kHz stereo) ──────────────────────
    // Mirrors AudioCaptureService's conversion strategy: the manual float32 path (no external deps) for the
    // common case, MediaFoundationResampler for anything else.

    private byte[] ConvertToPcm16(byte[] inputBuffer, int bytesRecorded, WaveFormat srcFormat)
    {
        if (srcFormat.SampleRate == 16000 && srcFormat.BitsPerSample == 16 && srcFormat.Channels == 1)
        {
            var copy = new byte[bytesRecorded];
            Buffer.BlockCopy(inputBuffer, 0, copy, 0, bytesRecorded);
            return copy;
        }

        if (srcFormat.Encoding == WaveFormatEncoding.IeeeFloat && srcFormat.BitsPerSample == 32)
            return ConvertFloat32ToPcm16(inputBuffer, bytesRecorded, srcFormat.SampleRate, srcFormat.Channels);

        try
        {
            using var ms = new MemoryStream(inputBuffer, 0, bytesRecorded);
            using var srcStream = new RawSourceWaveStream(ms, srcFormat);
            WaveStream pcmStream = srcFormat.Encoding != WaveFormatEncoding.Pcm
                ? WaveFormatConversionStream.CreatePcmStream(srcStream)
                : (WaveStream)srcStream;
            using var resampler = new MediaFoundationResampler(pcmStream, _targetFormat) { ResamplerQuality = 60 };
            using var output = new MemoryStream();
            byte[] buf = new byte[4096];
            int read;
            while ((read = resampler.Read(buf, 0, buf.Length)) > 0)
                output.Write(buf, 0, read);
            return output.ToArray();
        }
        catch (Exception ex)
        {
            Logger.Log($"[MeetingAudio] resampler failed: {ex.Message}");
            return [];
        }
    }

    private static byte[] ConvertFloat32ToPcm16(byte[] src, int byteCount, int srcRate, int srcChannels)
    {
        if (srcChannels <= 0) return [];
        int frameCount = byteCount / (4 * srcChannels);
        var mono = new float[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            float sum = 0;
            for (int ch = 0; ch < srcChannels; ch++)
                sum += BitConverter.ToSingle(src, (i * srcChannels + ch) * 4);
            mono[i] = sum / srcChannels;
        }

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
