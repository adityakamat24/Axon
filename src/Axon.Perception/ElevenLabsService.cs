using System.Buffers;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Axon.Core;
using NAudio.Wave;

namespace Axon.Perception;

/// <summary>
/// Synthesizes speech via the ElevenLabs streaming TTS endpoint and plays it back with NAudio.
///
/// <para>Latency design: the request is sent with <see cref="HttpCompletionOption.ResponseHeadersRead"/>
/// and reads raw 16-bit mono PCM (<c>output_format=pcm_24000</c>) off the chunked HTTP body as it
/// arrives, feeding it straight into a <see cref="BufferedWaveProvider"/> — no full-clip download and
/// no MP3 decode. A short lead silence + small pre-buffer warms the winmm device so the first syllable
/// is never clipped.</para>
///
/// <para>Completion: because <see cref="BufferedWaveProvider.ReadFully"/> is true the player never
/// self-terminates (Read always returns a full buffer, padding silence), so <c>PlaybackStopped</c>
/// cannot signal the end. Completion is detected by polling <see cref="BufferedWaveProvider.BufferedBytes"/>
/// down to 0 AFTER the network read loop finishes, plus a short drain delay for the in-flight device
/// buffers.</para>
/// </summary>
public class ElevenLabsService : ITtsProvider
{
    // pcm_24000 → signed 16-bit little-endian mono PCM @ 24 kHz. Supported by turbo/flash/multilingual.
    private const int SampleRate = 24000;
    private const int BytesPerSample = 2;            // 16-bit
    private const int Channels = 1;                  // ElevenLabs PCM is mono
    private const int LeadSilenceMs = 240;           // anti-clip warm-up cushion (320→240 in the speed pack; revert if the first word clips)
    private const int PrebufferRealMs = 170;         // real audio buffered before Play() (220→170 in the speed pack)
    private const int DeviceLatencyMs = 200;         // WaveOutEvent.DesiredLatency

    /// <summary>Empathic Voice: per-turn delivery nudge (Rushed→faster, Low→warmer). Null = base voice. Set by
    /// the companion from the local prosody read before each reply; cleared after.</summary>
    public Axon.Core.VoiceNudge? Mood { get; set; }

    /// <summary>
    /// Synthesizes speech and RETURNS the audio bytes instead of playing them — the phone companion's TTS
    /// (the phone plays the MP3 itself). Same voice/model/settings as the desk voice; mp3_44100_64 keeps the
    /// payload small over the LAN/WS.
    /// </summary>
    public async Task<byte[]> SynthesizeAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<byte>();
        var voiceId = _settings.ElevenLabsVoiceId;
        var url = $"{_settings.ElevenLabsApiUrl(voiceId)}?output_format=mp3_44100_64";
        var body = new
        {
            text,
            model_id = "eleven_flash_v2_5",
            voice_settings = new
            {
                stability = 0.45,
                similarity_boost = 0.80,
                style = 0.30,
                use_speaker_boost = true,
                speed = 1.0,
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(_settings.ElevenLabsApiKey))
            request.Headers.Add("xi-api-key", _settings.ElevenLabsApiKey);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using HttpResponseMessage response = await Http.SendAsync(request, linked.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new Exception($"ElevenLabs error {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false)}");
        return await response.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
    }

    private static readonly HttpClient Http = new();
    private readonly AppSettings _settings;
    private IWavePlayer? _player;                    // WaveOutEvent (winmm) — do NOT switch to WasapiOut
    private BufferedWaveProvider? _buffer;

    public bool IsPlaying => _player?.PlaybackState == PlaybackState.Playing;

    /// <summary>
    /// Fired on the thread pool the instant the first real PCM is buffered and <c>Play()</c> is issued —
    /// i.e. the moment audio actually begins, not after a full fetch. CompanionManager transitions to
    /// AppState.Speaking here, so the spinner now covers only the genuine first-byte latency.
    /// </summary>
    public event Action? PlaybackStarting;

    public ElevenLabsService(AppSettings settings)
    {
        _settings = settings;
    }

    /// <summary>
    /// Synthesizes text to speech and streams it. Fires <see cref="PlaybackStarting"/> at the first
    /// real audio and returns only after playback has fully drained (or is cancelled / errors).
    /// </summary>
    public async Task SpeakAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // Spoken-form safety net: even if the model leaves a stray "GB" / "%" in the reply, the voice
        // never reads the abbreviation literally. Conservative, unambiguous substitutions only.
        text = SpokenFormNormalizer.Normalize(text);

        var fmt = new WaveFormat(SampleRate, 16, Channels); // (sampleRate, bitsPerSample, channels)
        var sw = Stopwatch.StartNew();

        // A 30s ceiling around the whole stream so a hung connection can never wedge SpeakAsync.
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        CancellationToken token = linkedCts.Token;

        WaveOutEvent? player = null;
        try
        {
            // ── Build the streaming request (raw PCM) ──
            var voiceId = _settings.ElevenLabsVoiceId;
            var url = $"{_settings.ElevenLabsApiUrl(voiceId)}/stream?output_format=pcm_24000";

            // Empathic Voice: the per-turn mood nudge (small clamped deltas off the base settings).
            Axon.Core.VoiceNudge nudge = Mood ?? default;
            var body = new
            {
                text,
                // flash_v2_5: ElevenLabs' lowest-latency model and their own recommendation over turbo for
                // every use case (speed pack switch from turbo_v2_5; also cheaper per character).
                model_id = "eleven_flash_v2_5",
                voice_settings = new
                {
                    stability = Math.Clamp(0.45 + nudge.StabilityDelta, 0.30, 0.70), // turbo is jittery below .30
                    similarity_boost = 0.80,     // slightly lower than v2 to reduce artifacting
                    style = Math.Clamp(0.30 + nudge.StyleDelta, 0.10, 0.60),
                    use_speaker_boost = true,
                    speed = Math.Clamp(1.0 + nudge.SpeedDelta, 0.85, 1.20),
                },
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(body),
                    Encoding.UTF8,
                    "application/json"),
            };

            if (!string.IsNullOrWhiteSpace(_settings.ElevenLabsApiKey))
                request.Headers.Add("xi-api-key", _settings.ElevenLabsApiKey);
            // output_format governs the response media type; do not request audio/mpeg.

            // ResponseHeadersRead: returns as soon as headers arrive, before the body downloads —
            // this is the single biggest fix for the "slow / pause before it speaks" complaint.
            using HttpResponseMessage response =
                await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                var err = await response.Content.ReadAsStringAsync(token);
                throw new Exception($"ElevenLabs error {(int)response.StatusCode}: {err}");
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(token);

            // ── Build player + buffer; prepend lead silence (anti-clip) BEFORE any real audio ──
            _player?.Dispose();
            _player = null;
            _buffer = new BufferedWaveProvider(fmt)
            {
                BufferDuration = TimeSpan.FromSeconds(60), // generous headroom; backpressure (below) guards any longer reply
                DiscardOnBufferOverflow = false,
                ReadFully = true,                           // never starve the device (pads silence)
            };

            int silenceBytes = SampleRate * BytesPerSample * Channels * LeadSilenceMs / 1000;
            silenceBytes &= ~1; // round to an even (whole-sample) count
            _buffer.AddSamples(new byte[silenceBytes], 0, silenceBytes);

            player = new WaveOutEvent { DesiredLatency = DeviceLatencyMs, NumberOfBuffers = 3 };
            _player = player;
            player.Init(_buffer);

            // Register cancellation NOW — covers both the fetch and playback.
            using var reg = token.Register(() => { try { player.Stop(); } catch { /* already stopped */ } });

            // ── Read loop: pre-buffer, fire PlaybackStarting at first real audio, then Play ──
            int prebufferRealBytes = SampleRate * BytesPerSample * Channels * PrebufferRealMs / 1000;
            byte[] rent = ArrayPool<byte>.Shared.Rent(16384);
            bool started = false;
            int totalRealBytes = 0;
            try
            {
                int n;
                while ((n = await stream.ReadAsync(rent.AsMemory(0, rent.Length), token)) > 0)
                {
                    // Backpressure: once playback is draining the buffer, wait for room before adding
                    // more, so a long reply can never overflow it (the "Buffer full" bug). Before Play()
                    // the pre-buffer is tiny and cannot fill a 60s buffer, so we don't wait then.
                    while (started && _buffer.BufferedBytes + n > _buffer.BufferLength)
                        await Task.Delay(15, token).ConfigureAwait(false);
                    _buffer.AddSamples(rent, 0, n);
                    totalRealBytes += n;
                    if (!started && totalRealBytes >= prebufferRealBytes)
                    {
                        started = true;
                        PlaybackStarting?.Invoke();
                        player.Play();
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rent);
            }

            // Edge case: a reply shorter than the pre-buffer target never tripped `started`.
            if (!started)
            {
                PlaybackStarting?.Invoke();
                player.Play();
            }

            // ── Completion: drain the buffer (ReadFully=true never raises PlaybackStopped) ──
            // Only start polling AFTER the read loop has enqueued every byte, so a transient
            // mid-stream 0 can't stop us early.
            while (!token.IsCancellationRequested && _buffer.BufferedBytes > 0)
                await Task.Delay(20, token);

            // Flush the in-flight winmm device buffers.
            await Task.Delay(DeviceLatencyMs + 50, token);

            try { player.Stop(); } catch { /* already stopped */ }

            Logger.Log($"[TTS] Playback complete ({sw.ElapsedMilliseconds} ms, {totalRealBytes} bytes)");
        }
        catch (OperationCanceledException)
        {
            // Barge-in / 30s ceiling: normal flow. CompanionManager catches this as a normal interrupt.
            throw;
        }
        catch (Exception ex)
        {
            Logger.Error($"[TTS] {ex.Message}");
            throw;
        }
        finally
        {
            // Every exit path (success, cancel, error) leaves the device silent.
            _buffer?.ClearBuffer();
            try { player?.Stop(); } catch { /* already stopped */ }
        }
    }

    /// <summary>
    /// Barge-in: drop queued audio instantly (ClearBuffer) and stop the device, so up-to-10s of
    /// buffered PCM does not keep playing.
    /// </summary>
    public void StopPlayback()
    {
        _buffer?.ClearBuffer();
        try { _player?.Stop(); } catch { /* already stopped */ }
    }

    public void Dispose()
    {
        _player?.Dispose();
        _player = null;
        _buffer = null; // BufferedWaveProvider has no Dispose; just drop the reference.
    }
}
