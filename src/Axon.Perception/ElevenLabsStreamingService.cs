using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Axon.Core;
using NAudio.Wave;

namespace Axon.Perception;

/// <summary>
/// EXPERIMENTAL low-latency TTS over the ElevenLabs WebSocket <c>stream-input</c> endpoint: the reply text is
/// pushed in sentence-by-sentence as the model generates it, and audio is played as it streams back — so speech
/// starts on sentence 1 instead of after the whole reply. It is ONE WebSocket connection per spoken reply (text
/// chunks are messages on that single socket, NOT separate requests), so it adds no rate-limit/concurrency
/// footprint over the existing single HTTP call.
///
/// <para>Off by default (<c>AppSettings.EnableStreamingTts</c>) and the caller falls back to the proven HTTP
/// <see cref="ElevenLabsService"/> on any failure — the working voice loop is never at risk. Playback mirrors the
/// HTTP service exactly (24 kHz mono PCM into a <see cref="BufferedWaveProvider"/> + <see cref="WaveOutEvent"/>,
/// lead-silence anti-clip, drain-to-empty completion).</para>
/// </summary>
public sealed class ElevenLabsStreamingService
{
    private const int SampleRate = 24000;
    private const int BytesPerSample = 2;
    private const int Channels = 1;
    private const int LeadSilenceMs = 240;     // anti-clip cushion (320→240 in the speed pack; revert if the opening word clips)
    private const int PrebufferRealMs = 120;   // REAL audio before Play() (160→120 in the speed pack; every ms delays State→Speaking)
    private const int DeviceLatencyMs = 200;
    // First-audio watchdog: a healthy flash_v2_5 socket delivers its first audio in well under a second. If NONE
    // arrives within this window the connection is dead (a stale prewarmed socket) or the account is out of TTS
    // quota — in BOTH cases the server holds the socket open without ever sending audio. Bail fast so the caller
    // falls back to HTTP (or surfaces the on-island reply text) in ~6s instead of freezing the whole turn for the
    // 60s overall budget. Critically, until audio starts the state stays Processing (PlaybackStarting hasn't
    // fired), so the user can't barge-in to recover — the freeze is unrecoverable from the UI without this.
    private const int FirstAudioTimeoutMs = 6000;

    private readonly AppSettings _settings;
    private IWavePlayer? _player;
    private BufferedWaveProvider? _buffer;

    // One-slot PREWARMED socket: opened (TLS + init message) while the LLM is still reasoning, so the measured
    // ~300-450ms handshake never sits on the reply's critical path. Safe to hold across tool rounds because the
    // connect URI requests inactivity_timeout=180 — the original lazy-open existed precisely because the
    // DEFAULT ~20s idle timeout killed a socket opened before a multi-round turn finished.
    private readonly object _prewarmGate = new();
    private ClientWebSocket? _prewarmed;

    /// <summary>Fired on the first real audio (caller flips to AppState.Speaking), mirroring the HTTP service.</summary>
    public event Action? PlaybackStarting;

    public bool IsPlaying => _player?.PlaybackState == PlaybackState.Playing;

    public ElevenLabsStreamingService(AppSettings settings) => _settings = settings;

    private Uri StreamInputUri() => new(
        $"wss://api.elevenlabs.io/v1/text-to-speech/{_settings.ElevenLabsVoiceId}/stream-input" +
        // flash_v2_5: ElevenLabs' lowest-latency model (their guidance: prefer flash over turbo throughout).
        // auto_mode: the server triggers generation per full sentence — exactly what our SentenceBuffer sends —
        // instead of the manual chunk_length_schedule. inactivity_timeout=180 keeps a PREWARMED socket alive
        // across the tool rounds (default ~20s would kill it; see _prewarmed).
        "?model_id=eleven_flash_v2_5&output_format=pcm_24000&auto_mode=true&inactivity_timeout=180");

    /// <summary>Empathic Voice: per-turn delivery nudge (Rushed→faster, Low→warmer). Null = base voice. Must be
    /// set BEFORE PrewarmAsync — the prewarmed socket's init message snapshots these settings.</summary>
    public Axon.Core.VoiceNudge? Mood { get; set; }

    private object InitMessage()
    {
        Axon.Core.VoiceNudge nudge = Mood ?? default;
        return new
        {
            text = " ",
            voice_settings = new
            {
                stability = Math.Clamp(0.45 + nudge.StabilityDelta, 0.30, 0.70),
                similarity_boost = 0.80,
                style = Math.Clamp(0.30 + nudge.StyleDelta, 0.10, 0.60),
                use_speaker_boost = true,
                speed = Math.Clamp(1.0 + nudge.SpeedDelta, 0.85, 1.20),
            },
        };
    }

    /// <summary>
    /// Opens the WS + sends the init message AHEAD of the reply (fire-and-forget at turn start), parking the
    /// socket for <see cref="SpeakStreamAsync"/> to consume — the TLS handshake then never delays first audio.
    /// Any failure just means the speak path lazy-opens like before. Never throws.
    /// </summary>
    public async Task PrewarmAsync(CancellationToken ct = default)
    {
        lock (_prewarmGate)
        {
            if (_prewarmed is { State: WebSocketState.Open })
                return; // one warm socket is plenty
        }
        try
        {
            var ws = new ClientWebSocket();
            if (!string.IsNullOrWhiteSpace(_settings.ElevenLabsApiKey))
                ws.Options.SetRequestHeader("xi-api-key", _settings.ElevenLabsApiKey);
            await ws.ConnectAsync(StreamInputUri(), ct).ConfigureAwait(false);
            await SendJsonAsync(ws, InitMessage(), ct).ConfigureAwait(false);

            ClientWebSocket? stale = null;
            lock (_prewarmGate)
            {
                stale = _prewarmed;
                _prewarmed = ws;
            }
            stale?.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Log($"[TTS-stream] prewarm failed (speak path will lazy-open): {ex.Message}");
        }
    }

    /// <summary>Takes the prewarmed socket if one is open; null ⇒ the caller lazy-opens.</summary>
    private ClientWebSocket? TakePrewarmed()
    {
        lock (_prewarmGate)
        {
            ClientWebSocket? ws = _prewarmed;
            _prewarmed = null;
            if (ws is { State: WebSocketState.Open })
                return ws;
            ws?.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Opens one WS connection, streams text chunks read from <paramref name="text"/> into it (each chunk a
    /// <c>{"text": "...} </c> message), plays the returned audio as it arrives, and returns when the reply is
    /// fully spoken (or cancelled/errored). Throws on any WS/transport failure so the caller can fall back to the
    /// HTTP path. Barge-in: cancel <paramref name="ct"/> → the socket closes and playback stops.
    /// </summary>
    public async Task SpeakStreamAsync(ChannelReader<string> text, CancellationToken ct = default)
    {
        // LAZY OPEN: wait for the FIRST reply chunk before touching the socket. The model spends the
        // tool-call rounds producing NO reply text, so opening the WS eagerly would leave it idle and
        // ElevenLabs closes an idle stream-input socket on its inactivity timeout (~20s) — which on a
        // multi-round turn meant the socket was already dead by the time the reply streamed, yielding
        // silence. Waiting for the first chunk means the socket opens at the START of the spoken reply
        // (after the last tool round) and never idles. ct (the session token) still cancels on barge-in;
        // if the channel completes with no chunk (empty reply) we return having done nothing and the
        // caller speaks via the HTTP fallback.
        string? first = null;
        await foreach (string chunk in text.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(chunk)) { first = chunk; break; }
        }
        if (first is null)
            return; // no reply text ever streamed — nothing to speak

        var fmt = new WaveFormat(SampleRate, 16, Channels);
        // The 60s budget starts NOW (first chunk in hand), not during the tool rounds.
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        CancellationToken token = linked.Token;

        // Consume the PREWARMED socket when one is alive (its TLS handshake + init already happened under the
        // LLM round — the measured ~300-450ms vanishes from first-audio); otherwise lazy-open like before.
        ClientWebSocket? warm = TakePrewarmed();
        bool needsInit = warm is null;
        using ClientWebSocket ws = warm ?? new ClientWebSocket();
        if (needsInit && !string.IsNullOrWhiteSpace(_settings.ElevenLabsApiKey))
            ws.Options.SetRequestHeader("xi-api-key", _settings.ElevenLabsApiKey);

        // Signalled the instant real audio begins (PlaybackStarting fires from the receive loop). The watchdog
        // below races this against FirstAudioTimeoutMs and cancels a dead/quota-starved socket so the turn never
        // hangs for the full 60s budget waiting on audio that will never come.
        var firstAudio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFirstAudio() => firstAudio.TrySetResult();
        PlaybackStarting += OnFirstAudio;

        WaveOutEvent? player = null;
        try
        {
            if (needsInit)
                await ws.ConnectAsync(StreamInputUri(), token).ConfigureAwait(false);

            _buffer = new BufferedWaveProvider(fmt)
            {
                BufferDuration = TimeSpan.FromSeconds(120),
                DiscardOnBufferOverflow = false,
                ReadFully = true,
            };
            int silenceBytes = (SampleRate * BytesPerSample * Channels * LeadSilenceMs / 1000) & ~1;
            _buffer.AddSamples(new byte[silenceBytes], 0, silenceBytes);

            player = new WaveOutEvent { DesiredLatency = DeviceLatencyMs, NumberOfBuffers = 3 };
            _player = player;
            player.Init(_buffer);

            if (needsInit)
                await SendJsonAsync(ws, InitMessage(), token).ConfigureAwait(false);
            else
                Logger.Log("[TTS-stream] using prewarmed socket — handshake off the critical path");

            // Pump text chunks → WS while concurrently receiving audio → buffer/playback.
            var receive = ReceiveLoopAsync(ws, player, token);
            _ = WatchFirstAudioAsync(firstAudio.Task, timeoutCts, FirstAudioTimeoutMs, token);

            // Send the first chunk we already pulled to open the lazy WS, then continue with the rest.
            await SendJsonAsync(ws, new { text = first.EndsWith(' ') ? first : first + " " }, token).ConfigureAwait(false);
            await foreach (string chunk in text.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (string.IsNullOrEmpty(chunk)) continue;
                await SendJsonAsync(ws, new { text = chunk.EndsWith(' ') ? chunk : chunk + " " }, token).ConfigureAwait(false);
            }
            // Empty text flushes remaining audio and tells the server this generation is done.
            await SendJsonAsync(ws, new { text = "" }, token).ConfigureAwait(false);

            await receive.ConfigureAwait(false);            // drain all audio messages
            while (!token.IsCancellationRequested && _buffer.BufferedBytes > 0)
                await Task.Delay(20, token).ConfigureAwait(false);
            await Task.Delay(DeviceLatencyMs + 50, token).ConfigureAwait(false);
        }
        finally
        {
            PlaybackStarting -= OnFirstAudio;
            _buffer?.ClearBuffer();
            try { player?.Stop(); } catch { }
            player?.Dispose();
            if (ws.State == WebSocketState.Open)
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>
    /// Cancels <paramref name="timeoutCts"/> (→ the speak path's linked token) if no audio has begun within
    /// <see cref="FirstAudioTimeoutMs"/>. A healthy socket signals <paramref name="firstAudio"/> in well under a
    /// second; a dead/quota-starved one never does and would otherwise block the receive loop for the whole 60s
    /// budget. Once audio HAS started, this no-ops and the 60s overall cap governs the rest of the reply.
    /// </summary>
    internal static async Task WatchFirstAudioAsync(Task firstAudio, CancellationTokenSource timeoutCts, int timeoutMs, CancellationToken token)
    {
        try { await Task.Delay(timeoutMs, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; } // barge-in or the overall cap already ended the turn
        if (firstAudio.IsCompleted)
            return; // audio is flowing — let it play out under the 60s budget
        Logger.Log($"[TTS-stream] no audio within {timeoutMs / 1000}s — abandoning the socket " +
                   "(dead connection or out of TTS quota); falling back to HTTP / the on-island reply text");
        try { timeoutCts.Cancel(); } catch { }
    }

    /// <summary>Stops playback immediately (barge-in), discarding any buffered audio + any parked warm socket.</summary>
    public void Stop()
    {
        try { _buffer?.ClearBuffer(); _player?.Stop(); } catch { }
        ClientWebSocket? stale;
        lock (_prewarmGate) { stale = _prewarmed; _prewarmed = null; }
        stale?.Dispose();
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, WaveOutEvent player, CancellationToken ct)
    {
        var rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var msg = new StringBuilder();
        bool started = false;
        int totalRealBytes = 0;
        int prebufferRealBytes = SampleRate * BytesPerSample * Channels * PrebufferRealMs / 1000;
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                WebSocketReceiveResult res;
                msg.Clear();
                do
                {
                    res = await ws.ReceiveAsync(new ArraySegment<byte>(rented), ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close) return;
                    msg.Append(Encoding.UTF8.GetString(rented, 0, res.Count));
                }
                while (!res.EndOfMessage);

                using var doc = JsonDocument.Parse(msg.ToString());
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("audio", out JsonElement audioEl) && audioEl.ValueKind == JsonValueKind.String)
                {
                    string? b64 = audioEl.GetString();
                    if (!string.IsNullOrEmpty(b64))
                    {
                        byte[] pcm = Convert.FromBase64String(b64);
                        _buffer!.AddSamples(pcm, 0, pcm.Length);
                        totalRealBytes += pcm.Length;
                        // Start only once a real cushion is buffered (not on the first tiny chunk), so the
                        // device never begins under-fed and clips the opening word.
                        if (!started && totalRealBytes >= prebufferRealBytes)
                        {
                            started = true;
                            PlaybackStarting?.Invoke();
                            player.Play();
                        }
                    }
                }
                if (root.TryGetProperty("isFinal", out JsonElement fin) && fin.ValueKind == JsonValueKind.True)
                {
                    // A reply shorter than the prebuffer target never tripped `started` — flush it now.
                    if (!started && totalRealBytes > 0)
                    {
                        started = true;
                        PlaybackStarting?.Invoke();
                        player.Play();
                    }
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
            // Do NOT fake a PlaybackStarting when no audio arrived: the caller uses "did PlaybackStarting
            // fire?" to decide whether to fall back to the HTTP path. Signalling here would mask a silent
            // failure (WS closed before any audio) and the reply would never be spoken.
        }
    }

    private static Task SendJsonAsync(ClientWebSocket ws, object payload, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        return ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, endOfMessage: true, ct);
    }
}
