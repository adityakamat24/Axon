using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;

namespace Axon.Perception;

/// <summary>
/// Streams PCM16 audio to AssemblyAI's real-time transcription WebSocket API (v3).
///
/// AssemblyAI Streaming v3 protocol (corrected):
///   URL:     wss://streaming.assemblyai.com/v3/ws
///   Params:  ?sample_rate=16000&encoding=pcm_s16le&speech_model=u3-rt-pro
///   Auth:    Authorization: {api_key}  (request header)
///   Audio:   binary PCM16 frames (little-endian, 50–1000ms chunks)
///
///   Server → Client message types (field: "type"):
///     "Begin"       – session started  { id, expires_at }
///     "Turn"        – transcript       { transcript, end_of_turn, words, ... }
///     "Termination" – session ended    { audio_duration_seconds, session_duration_seconds }
///
///   Client → Server control (JSON text frames), per the Universal-3 Pro (U3-Pro) migration:
///     {"type":"ForceEndpoint"}  — finalize current turn immediately
///                                 (replaces the legacy {"force_end_utterance":true})
///     {"type":"Terminate"}      — close the session cleanly before socket close
/// </summary>
public class AssemblyAIService : Axon.Core.ISttProvider // ISttProvider : IAsyncDisposable
{
    private readonly string _apiKey;
    private readonly IReadOnlyList<string> _keyterms;
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private int _messagesReceived;

    public event Action<string>? InterimTranscriptReceived;
    public event Action<string>? FinalTranscriptReceived;

    /// <summary>Word timing of the final turn — (wordCount, spokenMs from first word start to last word end).
    /// Fired just before <see cref="FinalTranscriptReceived"/>; feeds the LOCAL prosody read (Empathic Voice).</summary>
    public event Action<int, int>? TurnTimingReceived;
    /// <summary>
    /// Fires when the WebSocket receive loop exits for any reason (clean close, error, cancellation).
    /// CompanionManager uses this to unblock the transcript TCS immediately instead of timing out.
    /// </summary>
    public event Action? ReceiveLoopEnded;

    public bool IsConnected => _ws?.State == WebSocketState.Open;

    /// <param name="apiKey">AssemblyAI API key (sent as the Authorization header).</param>
    /// <param name="keyterms">Domain words to bias recognition toward (e.g. "Axon"); null/empty ⇒ none.</param>
    public AssemblyAIService(string apiKey, IReadOnlyList<string>? keyterms = null)
    {
        _apiKey = apiKey;
        _keyterms = keyterms ?? Array.Empty<string>();
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ws = new ClientWebSocket();
        _ws.Options.SetRequestHeader("Authorization", _apiKey);

        var uri = BuildStreamingUri(_keyterms);
        await _ws.ConnectAsync(uri, _cts.Token);

        _ = ReceiveLoopAsync(_cts.Token);
    }

    /// <summary>
    /// Builds the v3 streaming connect URL. u3-rt-pro = Universal-3 Real-Time Pro (highest accuracy, ~300ms).
    /// When <paramref name="keyterms"/> is non-empty, appends <c>keyterms_prompt</c> as a URL-encoded JSON array
    /// (the documented domain-terminology-boost param) so unusual names like "Axon" are recognized reliably.
    /// Pure + internal so it is unit-testable without opening a socket.
    /// </summary>
    internal static Uri BuildStreamingUri(IReadOnlyList<string> keyterms)
    {
        const string baseUrl = "wss://streaming.assemblyai.com/v3/ws?sample_rate=16000&encoding=pcm_s16le&speech_model=u3-rt-pro";
        var terms = keyterms?.Where(t => !string.IsNullOrWhiteSpace(t)).ToArray() ?? Array.Empty<string>();
        if (terms.Length == 0)
            return new Uri(baseUrl);

        string jsonArray = JsonSerializer.Serialize(terms);             // e.g. ["Axon"]
        return new Uri($"{baseUrl}&keyterms_prompt={Uri.EscapeDataString(jsonArray)}");
    }

    // PRE-BEGIN BUFFER (speed pack): the server only transcribes audio sent AFTER its "Begin" message, which
    // lands ~400-490ms after connect (measured) — a fast speaker's first words on a fresh session (every
    // follow-up window) were fed to a not-ready session and lost. Until Begin arrives, chunks queue here
    // (bounded ~5s) and flush in order the moment the session opens.
    private readonly object _preBeginGate = new();
    private List<byte[]>? _preBegin = new();
    private int _preBeginBytes;
    private const int PreBeginMaxBytes = 16000 * 2 * 5; // ~5s of PCM16 @ 16kHz mono

    // FRAME COALESCER: AssemblyAI's protocol REQUIRES every binary message to carry 50-1000ms of audio —
    // a single 40ms send kills the whole session with error 3007 (the "Bluetooth mic never responds" bug:
    // BT hands-free captures emit small variable chunks; the laptop array's ~100ms chunks masked this).
    // ALL outgoing audio accumulates here and ships in ~100ms+ frames, device-agnostic.
    private readonly List<byte> _frame = new(8192);
    private const int MinFrameBytes = 16000 * 2 * 100 / 1000;  // 100ms of PCM16 @ 16kHz mono
    private const int MaxFrameBytes = 16000 * 2 * 900 / 1000;  // stay well under the 1000ms protocol cap

    public async Task SendAudioAsync(byte[] pcm16Chunk, CancellationToken ct = default)
    {
        if (_ws?.State != WebSocketState.Open) return;

        lock (_preBeginGate)
        {
            if (_preBegin is { } queue) // Begin not seen yet — buffer instead of feeding a not-ready session
            {
                if (_preBeginBytes + pcm16Chunk.Length <= PreBeginMaxBytes)
                {
                    queue.Add(pcm16Chunk);
                    _preBeginBytes += pcm16Chunk.Length;
                }
                return;
            }
        }
        await SendCoalescedAsync(pcm16Chunk, ct).ConfigureAwait(false);
    }

    /// <summary>Accumulates audio and ships protocol-legal ~100-900ms frames; sub-frame remainders wait for more audio.</summary>
    private async Task SendCoalescedAsync(byte[] chunk, CancellationToken ct)
    {
        byte[]? payload = null;
        lock (_frame)
        {
            _frame.AddRange(chunk);
            if (_frame.Count >= MinFrameBytes)
            {
                int take = Math.Min(_frame.Count, MaxFrameBytes);
                take &= ~1; // whole samples
                payload = _frame.GetRange(0, take).ToArray();
                _frame.RemoveRange(0, take);
            }
        }
        if (payload is not null && _ws?.State == WebSocketState.Open)
            await _ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
    }

    /// <summary>Ships any sub-frame remainder, padded with silence up to the 50ms protocol minimum.</summary>
    private async Task FlushFrameAsync(CancellationToken ct)
    {
        byte[]? payload = null;
        lock (_frame)
        {
            if (_frame.Count > 0)
            {
                int minLegal = 16000 * 2 * 60 / 1000; // 60ms — comfortably above the 50ms floor
                while (_frame.Count < minLegal) _frame.Add(0);
                payload = _frame.ToArray();
                _frame.Clear();
            }
        }
        if (payload is not null && _ws?.State == WebSocketState.Open)
            await _ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
    }

    /// <summary>Flushes the pre-Begin queue (coalesced into legal frames) once the session is live.</summary>
    private async Task FlushPreBeginAsync()
    {
        List<byte[]>? queued;
        lock (_preBeginGate)
        {
            queued = _preBegin;
            _preBegin = null; // from now on SendAudioAsync streams (coalesced) directly
        }
        if (queued is null || queued.Count == 0 || _ws?.State != WebSocketState.Open)
            return;
        Logger.Log($"[ASR] session begun — flushing {queued.Count} buffered chunk(s) ({_preBeginBytes / 32} ms of audio)");
        foreach (byte[] chunk in queued)
        {
            if (_ws?.State != WebSocketState.Open) return;
            await SendCoalescedAsync(chunk, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Explicit <see cref="Axon.Core.ISttProvider"/> implementation. The interface member is the 1-arg
    /// <c>SendAudioAsync(byte[])</c>; our public method takes an extra optional <c>CancellationToken</c>, which
    /// does NOT implicitly satisfy the interface, so we forward to it (no cancellation token at the call site —
    /// the live caller, OnAudioChunk, also calls it without one).
    /// </summary>
    Task Axon.Core.ISttProvider.SendAudioAsync(byte[] pcm16) => SendAudioAsync(pcm16);

    public async Task FinalizeAsync(CancellationToken ct = default)
    {
        if (_ws?.State != WebSocketState.Open)
        {
            Logger.Log("[ASR] FinalizeAsync: WebSocket not open");
            return;
        }
        // Ship the coalescer's remainder first — the user's last fraction of a word must reach the session
        // before the endpoint is forced.
        await FlushFrameAsync(ct).ConfigureAwait(false);
        // v3 control message — force end of current turn.
        // U3-Pro migration: the typed {"type":"ForceEndpoint"} frame replaces the
        // legacy {"force_end_utterance":true} message.
        var msg = JsonSerializer.Serialize(new { type = "ForceEndpoint" });
        Logger.Log($"[ASR] Sending: {msg}");
        var bytes = Encoding.UTF8.GetBytes(msg);
        await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[65536];
        var sb = new StringBuilder();

        try
        {
            while (_ws?.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    Logger.Log($"[ASR] Closed by server: {_ws.CloseStatus} {_ws.CloseStatusDescription}");
                    break;
                }

                sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (!result.EndOfMessage) continue;

                var raw = sb.ToString();
                sb.Clear();

                _messagesReceived++;
                Logger.Log($"[ASR] Msg #{_messagesReceived}: {raw}");
                ParseMessage(raw);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex)
        {
            Logger.Log($"[ASR] WebSocket error: {ex.Message}");
        }
        finally
        {
            // Always fire so CompanionManager can unblock the TCS immediately
            // rather than waiting for the full 5-second timeout.
            ReceiveLoopEnded?.Invoke();
        }
    }

    private void ParseMessage(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node == null) return;

            var type = node["type"]?.GetValue<string>();

            switch (type)
            {
                case "Begin":
                    Logger.Log($"[ASR] Session begun (id={node["id"]?.GetValue<string>()})");
                    _ = FlushPreBeginAsync(); // release the pre-Begin audio buffer into the now-live session
                    break;

                case "Turn":
                    // v3 uses a single "Turn" message for both interim and final.
                    // end_of_turn=false → interim, end_of_turn=true → final/complete turn
                    var transcript = node["transcript"]?.GetValue<string>() ?? "";
                    var endOfTurn = node["end_of_turn"]?.GetValue<bool>() ?? false;

                    if (endOfTurn)
                    {
                        // Word timing for the LOCAL prosody read (Empathic Voice): the words[] array already
                        // arrives with start/end ms — measure speech span, no new network. Fired BEFORE the
                        // final transcript so the consumer has timing in hand when the transcript settles.
                        if (TurnTimingReceived is { } timing && node["words"] is JsonArray words && words.Count > 0)
                        {
                            try
                            {
                                long first = words[0]?["start"]?.GetValue<long>() ?? 0;
                                long last = words[^1]?["end"]?.GetValue<long>() ?? first;
                                timing(words.Count, (int)Math.Max(0, last - first));
                            }
                            catch { /* timing is best-effort garnish */ }
                        }
                        // Always fire for final turns, including empty ones (silence).
                        // CompanionManager resolves the TCS immediately; empty string
                        // is treated as "nothing heard" upstream.
                        FinalTranscriptReceived?.Invoke(transcript);
                    }
                    else if (!string.IsNullOrWhiteSpace(transcript))
                    {
                        InterimTranscriptReceived?.Invoke(transcript);
                    }
                    break;

                case "Termination":
                    Logger.Log($"[ASR] Session terminated: audio={node["audio_duration_seconds"]}s");
                    break;

                default:
                    Logger.Log($"[ASR] Unknown message type: {type ?? "(null)"}");
                    break;
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[ASR] Parse error: {ex.Message} — raw: {json}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        Logger.Log($"[ASR] Disposing (msgs received: {_messagesReceived})");

        // U3-Pro migration: send a typed {"type":"Terminate"} text frame to end the
        // session cleanly before closing the socket. Best-effort — swallow any errors.
        if (_ws?.State == WebSocketState.Open)
        {
            try
            {
                var terminate = JsonSerializer.Serialize(new { type = "Terminate" });
                var bytes = Encoding.UTF8.GetBytes(terminate);
                await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch { }
        }

        _cts?.Cancel();
        if (_ws?.State == WebSocketState.Open)
        {
            try { await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); }
            catch { }
        }
        _ws?.Dispose();
        _cts?.Dispose();
    }
}
