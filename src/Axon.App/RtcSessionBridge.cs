using System.Net.WebSockets;
using System.Text;
using Axon.Core;

namespace Axon;

/// <summary>
/// Bridges the WebRTC DataChannel duplex text-frame stream to <see cref="RemoteSessionService"/>
/// EXACTLY as the LAN WebSocket transport does.
///
/// The bridge adapts the DataChannel (which delivers individual text frames) to the same
/// WebSocket-shaped interface that RemoteSessionService already uses.  The EXISTING session
/// protocol (RemoteProtocol JSON frames, the bearer-token auth handshake, turn handling,
/// confirmation routing, voice-in PCM) rides this channel unchanged.
///
/// AUTH: The DataChannel being E2E DTLS-encrypted does NOT skip the app-level bearer-token check.
/// The phone derives the auth token from the pairing code (RtcPairing.DeriveAuthToken) and sends
/// it as the "token" field of its first "text" or session-open frame.  This bridge extracts the
/// token from the first frame and authenticates it against the paired-device store exactly as
/// the WebSocket transport does at wss://host/api/session?token=...
///
/// FRAME MAPPING (the DataChannel is text-only; everything rides E2E-encrypted text frames):
///   in:  RemoteProtocol JSON frames → RemoteSessionService (text turns, confirms, boards_list/board_get)
///   in:  {t:"voice_chunk",seq,b:"&lt;base64 PCM16@16k&gt;"} → VoiceFraming fast path → the SAME ASR
///        instance the LAN binary frames feed (voice-in over WebRTC — Phase B, live)
///   out: small frames verbatim; large audio → {t:"audio_chunk",seq,last,b,fmt}; any other large
///        frame (board/board_data/boards) → {t:"board_chunk",seq,total,data} — all ≤16 KB per
///        message with bufferedAmount backpressure between chunks (see DataChannelWebSocket)
///
/// SESSION LIFECYCLE:
///   OnDataChannelOpened → start RunAsync (fires RemoteProtocol.State("idle"))
///   OnDataChannelClosed → cancel RunAsync
///   App disposes bridge  → cancel RunAsync + dispose session
/// </summary>
public sealed class RtcSessionBridge : IAsyncDisposable
{
    private readonly RtcPeerHost _peerHost;
    private readonly Func<string, Task<CompanionManager.RemoteTurnResult?>> _runTurn;
    private readonly Func<string, Task<RemoteAudio>> _synthesize;
    private readonly Func<ISttProvider> _sttFactory;
    private readonly Func<string, string, Task> _audit;
    private readonly AppSettings _settings;

    private RemoteSessionService? _session;
    private CancellationTokenSource? _sessionCts;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);

    // App-layer auth gate: the session does NOT start on channel-open. It starts ONLY after the phone's FIRST
    // DataChannel frame ({t:"auth",token:...}) authenticates against the paired-device store. 1 = still awaiting
    // (and gating) the auth frame; 0 = authenticated, frames flow to the session. Reset on every channel open.
    private int _awaitingAuth;

    // Fake WebSocket adapter that routes DataChannel frames through the existing RemoteSessionService.
    private DataChannelWebSocket? _fakeWs;

    public RtcSessionBridge(
        RtcPeerHost peerHost,
        Func<string, Task<CompanionManager.RemoteTurnResult?>> runTurn,
        Func<string, Task<RemoteAudio>> synthesize,
        Func<ISttProvider> sttFactory,
        Func<string, string, Task> audit,
        AppSettings settings)
    {
        _peerHost = peerHost ?? throw new ArgumentNullException(nameof(peerHost));
        _runTurn = runTurn;
        _synthesize = synthesize;
        _sttFactory = sttFactory;
        _audit = audit;
        _settings = settings;

        _peerHost.DataChannelOpened += OnDataChannelOpened;
        _peerHost.DataChannelClosed += OnDataChannelClosed;
        _peerHost.DataChannelMessage += OnDataChannelMessage;
    }

    // ── Confirmation routing (App.xaml.cs wires this) ────────────────────────

    /// <summary>Routes a §12 confirmation to the active RTC session, if any.</summary>
    public bool TryRouteConfirmation(ConfirmationRequest req, TaskCompletionSource<bool> tcs) =>
        _session?.TryRouteConfirmation(req, tcs) == true;

    /// <summary>Pushes a glass-box activity line to the active RTC session. Best-effort.</summary>
    public void PushActivity(string text) => _session?.PushActivity(text);

    // ── Board browsing seams (App.xaml.cs wires these to SqliteBoardStore) ───

    /// <summary>Lists the saved boards for the phone's drawer; copied onto each new session.</summary>
    public Func<IReadOnlyList<BoardRecord>>? ListBoards { get; set; }

    /// <summary>Fetches one saved board by name; copied onto each new session.</summary>
    public Func<string, BoardRecord?>? GetBoard { get; set; }

    /// <summary>F4 phone→PC share seam; copied onto each new session (same pattern as ListBoards/GetBoard).</summary>
    public Action<string, string>? PhoneShareReceived { get; set; }

    /// <summary>
    /// F4 send_to_phone over RTC: pushes an item to the active session's tray. Returns false when no
    /// authenticated session exists yet (no DataChannel opened, or the auth frame hasn't landed) — the
    /// honest "phone isn't connected" signal, never a silent queue.
    /// </summary>
    public bool PushPhoneItem(string kind, string value) => _session?.PushPhoneItem(kind, value) == true;

    // ── Desktop visibility of phone sessions (App.xaml.cs wires these to a passive tray balloon) ──
    // Audit rows already exist for both outcomes (remote.rtc.auth_ok / remote.rtc.auth_refused) — these
    // events just SURFACE the same moment to the desktop UI instead of duplicating the audit write.

    /// <summary>A phone's first-frame bearer authenticated; carries the paired device's display name.</summary>
    public event Action<string>? PhoneAuthenticated;

    /// <summary>A phone connected but its first-frame bearer did NOT match any paired device; the peer was dropped.</summary>
    public event Action? PhoneAuthRefused;

    // ── DataChannel event handlers ───────────────────────────────────────────

    private void OnDataChannelOpened()
    {
        // App-layer auth is NOT done here. The DTLS-encrypted DataChannel proves the peer holds the pairing code
        // (the signaling seal is keyed by it), but NOT that the device is still paired/authorized — "Unpair device"
        // must be able to revoke RTC. So we DEFER the session: the phone's first frame is its bearer
        // ({t:"auth",token:DeriveAuthToken(code)}); we verify THAT against the paired-device store (constant-time,
        // exactly like the LAN /api/session path) before any turn/voice frame is processed. Fail closed on miss.
        Interlocked.Exchange(ref _awaitingAuth, 1);
        Logger.Log("[Rtc] DataChannel opened — awaiting auth frame");
        // Tear down any stale session from a previous peer (a new offer = new peer).
        _ = Task.Run(async () =>
        {
            await _sessionGate.WaitAsync();
            try { StopSession(); }
            finally { _sessionGate.Release(); }
        });
    }

    private void OnDataChannelClosed()
    {
        Interlocked.Exchange(ref _awaitingAuth, 0);
        _ = Task.Run(async () =>
        {
            await _sessionGate.WaitAsync();
            try
            {
                StopSession();
            }
            finally
            {
                _sessionGate.Release();
            }
        });
    }

    private void OnDataChannelMessage(string text)
    {
        // ── App-layer device auth (fail closed) ──
        // The FIRST frame after open must be the bearer; until it authenticates, NOTHING reaches the session.
        if (Volatile.Read(ref _awaitingAuth) == 1)
        {
            PairedDevice? device = TryAuthenticateFirstFrame(text, _settings.RemotePairedDevices);
            if (device is null)
            {
                // Unknown / absent / revoked bearer — refuse the session and drop the peer. No synthetic device,
                // no turn processing. This is what makes revocation real: a removed device's bearer fails here.
                Interlocked.Exchange(ref _awaitingAuth, 0);
                Logger.Log("[Rtc] auth FAILED — first frame not a valid device bearer; refusing session");
                _ = _audit("remote.rtc.auth_refused", "rtc");
                PhoneAuthRefused?.Invoke();
                try { _peerHost.DisconnectPeer(); } catch { }
                return;
            }
            // Authenticated: open the session for THIS device. The auth frame itself is consumed (not replayed
            // into the session — the session protocol has no "auth" turn). Subsequent frames flow normally.
            Interlocked.Exchange(ref _awaitingAuth, 0);
            Logger.Log($"[Rtc] auth OK — session authorized as {device.Name}");
            _ = _audit("remote.rtc.auth_ok", device.Name);
            PhoneAuthenticated?.Invoke(device.Name);
            _ = Task.Run(() => StartSessionAsync(device));
            return;
        }

        // voice_chunk frames arrive ~8×/s while the mic is held — don't log each one.
        if (!text.StartsWith("{\"t\":\"voice_chunk\"", StringComparison.Ordinal))
            Logger.Log("[Rtc] rx frame: " + text.Substring(0, Math.Min(50, text.Length)));
        // All frames (voice_chunk included) ride the queue in arrival order; the session's receive
        // loop has a dedicated fast path that decodes voice_chunk PCM and feeds the ASR.
        _fakeWs?.Inject(text);
    }

    /// <summary>
    /// PURE app-layer auth for the phone's first DataChannel frame: the phone sends {t:"auth",token:&lt;bearer&gt;}
    /// where the bearer is RtcPairing.DeriveAuthToken(code). Verifies that PRESENTED token against the paired-device
    /// store with the same constant-time check the LAN /api/session path uses (RemotePairing.Authenticate →
    /// FixedTimeEquals over the stored SHA-256 hash). Returns the matched device, or null when the frame is not a
    /// well-formed auth frame OR no paired device matches (fail closed — caller refuses the session). No I/O, no
    /// fabricated device, no derive-from-our-own-settings: only what the peer actually presents is trusted.
    /// </summary>
    internal static PairedDevice? TryAuthenticateFirstFrame(string firstFrameJson, string? pairedDevicesJson)
    {
        RemoteProtocol.Msg? msg = RemoteProtocol.Parse(firstFrameJson);
        if (msg is null || !string.Equals(msg.T, "auth", StringComparison.Ordinal) ||
            string.IsNullOrEmpty(msg.Token))
            return null;
        var devices = RemotePairing.DeserializeDevices(pairedDevicesJson);
        return RemotePairing.Authenticate(msg.Token!, devices);
    }

    // ── Session lifecycle ────────────────────────────────────────────────────

    private async Task StartSessionAsync(PairedDevice device)
    {
        await _sessionGate.WaitAsync();
        try
        {
            // Stop any previous session first.
            StopSession();

            var cts = new CancellationTokenSource();
            _sessionCts = cts;

            // Create the fake WebSocket that plumbs DataChannel frames ↔ RemoteSessionService.
            // Wire bufferedAmount so audio chunking can back-pressure against the send buffer.
            var fakeWs = new DataChannelWebSocket(
                text => _peerHost.Send(text),
                bufferedAmount: () => _peerHost.BufferedAmount);
            _fakeWs = fakeWs;

            var session = new RemoteSessionService(
                fakeWs, device, _runTurn, _synthesize, _sttFactory, _audit);
            // Board browsing rides the same session protocol on every transport.
            session.ListBoards = ListBoards;
            session.GetBoard = GetBoard;
            // F4 send-to-phone/PC rides the same session protocol on every transport too.
            session.PhoneShareReceived = PhoneShareReceived;
            _session = session;

            // Run the session on a background task; it pumps until the channel closes or is cancelled.
            _ = Task.Run(async () =>
            {
                try
                {
                    await session.RunAsync(cts.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Logger.Log($"[Rtc] session error: {ex.Message}");
                }
                finally
                {
                    Logger.Log("[Rtc] session ended");
                }
            });
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private void StopSession()
    {
        // Called under _sessionGate.
        var cts = _sessionCts;
        _sessionCts = null;
        _session = null;
        _fakeWs = null;
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        _peerHost.DataChannelOpened -= OnDataChannelOpened;
        _peerHost.DataChannelClosed -= OnDataChannelClosed;
        _peerHost.DataChannelMessage -= OnDataChannelMessage;

        await _sessionGate.WaitAsync();
        try { StopSession(); }
        finally
        {
            _sessionGate.Release();
            _sessionGate.Dispose();
        }
    }
}

/// <summary>
/// A minimal WebSocket facade that adapts a DataChannel's text-frame stream to the
/// <see cref="System.Net.WebSockets.WebSocket"/> API that <see cref="RemoteSessionService"/> expects.
///
/// Inbound frames are enqueued and delivered via the standard ReceiveAsync pattern.
/// Outbound frames are forwarded to the DataChannel via the supplied <paramref name="send"/> delegate.
///
/// OVERSIZED OUTBOUND FRAMES are split transparently so the session code stays transport-agnostic:
///   • audio frames → audio_chunk frames via <see cref="VoiceFraming.ChunkAudio"/> (cancellable by
///     voice_cancel barge-in via <see cref="CancelAudioSend"/>);
///   • everything else (board / board_data / boards — a rebuilt spec board is ~300 KB) →
///     board_chunk frames via <see cref="VoiceFraming.ChunkFrame"/>.
/// Between chunks the sender respects the DataChannel's bufferedAmount (poll/threshold — wait while
/// the SCTP queue holds more than <see cref="VoiceFraming.BackpressureHighWaterBytes"/>), so a big
/// board can never flood the channel out from under a voice turn.
/// </summary>
internal sealed class DataChannelWebSocket : System.Net.WebSockets.WebSocket
{
    private readonly Action<string> _send;
    // Returns the DataChannel's current bufferedAmount (bytes queued but not yet sent). Used for
    // backpressure: if the channel is backed up we yield before sending more chunks. A null func
    // means no backpressure (e.g. in tests).
    private readonly Func<long>? _bufferedAmount;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _queue = new();
    private readonly SemaphoreSlim _available = new(0);
    private WebSocketState _state = WebSocketState.Open;
    private readonly System.Text.Encoding _utf8 = System.Text.Encoding.UTF8;
    // Fired by CancelAudioSend() so an in-progress chunked audio reply stops immediately.
    private CancellationTokenSource _audioCts = new();

    // Backpressure poll cadence and per-frame wait budget (threshold lives in VoiceFraming.ShouldYield).
    private const int BackpressureCheckIntervalMs = 10;
    private const int BackpressureMaxWaitMs = 5000;

    public DataChannelWebSocket(Action<string> send, Func<long>? bufferedAmount = null)
    {
        _send = send;
        _bufferedAmount = bufferedAmount;
    }

    /// <summary>Injects an inbound text frame from the DataChannel into the receive queue.</summary>
    public void Inject(string text)
    {
        _queue.Enqueue(text);
        _available.Release();
    }

    /// <summary>
    /// Cancels any in-progress chunked audio send (called on voice_cancel / barge-in).
    /// Replaces the internal CTS so the next audio send starts fresh.
    /// </summary>
    public void CancelAudioSend()
    {
        var old = System.Threading.Interlocked.Exchange(ref _audioCts, new CancellationTokenSource());
        try { old.Cancel(); } catch { }
        try { old.Dispose(); } catch { }
    }

    /// <summary>Marks the socket as closed (causes ReceiveAsync to return a Close message).</summary>
    public void MarkClosed()
    {
        _state = WebSocketState.Closed;
        _available.Release(); // unblock any pending ReceiveAsync
    }

    // ── WebSocket overrides ─────────────────────────────────────────────────

    public override WebSocketState State => _state;
    public override string? SubProtocol => null;
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;

    public override async Task<WebSocketReceiveResult> ReceiveAsync(
        ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_state == WebSocketState.Closed)
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);

            if (_queue.TryDequeue(out string? text))
            {
                byte[] bytes = _utf8.GetBytes(text);
                int count = Math.Min(bytes.Length, buffer.Count);
                Array.Copy(bytes, 0, buffer.Array!, buffer.Offset, count);
                // RemoteSessionService reassembles multi-segment messages, so EndOfMessage=true is safe
                // here since we enqueue one complete message per Inject call.
                return new WebSocketReceiveResult(count, WebSocketMessageType.Text, endOfMessage: true);
            }

            await _available.WaitAsync(cancellationToken);
        }
    }

    public override async Task SendAsync(
        ArraySegment<byte> buffer, WebSocketMessageType messageType,
        bool endOfMessage, CancellationToken cancellationToken)
    {
        if (_state != WebSocketState.Open) return;
        if (messageType != WebSocketMessageType.Text) return; // binary not used over RTC

        string json = _utf8.GetString(buffer.Array!, buffer.Offset, buffer.Count);

        // Detect audio frames that would exceed the DataChannel's safe frame limit and split them.
        // PRECISE prefix match — RemoteProtocol.Serialize always puts "t" first, and a board's html
        // could legitimately CONTAIN the text "t":"audio" (a Contains() check would mangle it).
        // Use a linked token so either session-cancel OR voice_cancel aborts the send.
        if (json.StartsWith("{\"t\":\"audio\",", StringComparison.Ordinal) &&
            json.Length > VoiceFraming.MaxChunkBase64Chars + 64)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _audioCts.Token);
            await SendChunkedAudioAsync(json, linked.Token);
            return;
        }

        // Any OTHER oversized frame (board html ~300 KB, big board_data refresh, a long boards list)
        // is split into board_chunk frames — a single send would be dropped by RtcPeerHost's frame
        // guard and can exceed what mobile WebRTC stacks accept in one message.
        if (_utf8.GetByteCount(json) > VoiceFraming.MaxPlainFrameBytes)
        {
            await SendChunkedFrameAsync(json, cancellationToken);
            return;
        }

        try { _send(json); }
        catch (Exception ex) { Logger.Log($"[Rtc] bridge send failed: {ex.Message}"); }
    }

    /// <summary>
    /// Splits one oversized serialized frame into {t:"board_chunk",seq,total,data} frames (base64 of
    /// the frame's UTF-8, ≤ <see cref="VoiceFraming.MaxChunkBase64Chars"/> chars per chunk) and sends
    /// them with bufferedAmount backpressure between chunks. NOT cancellable by voice barge-in — a
    /// board render must survive the user talking over the spoken reply. Swallows cancellation (the
    /// session is closing); the phone's reassembler has a staleness timer for half-delivered groups.
    /// </summary>
    private async Task SendChunkedFrameAsync(string frameJson, CancellationToken ct)
    {
        var frames = VoiceFraming.ChunkFrame(frameJson);
        Logger.Log($"[Rtc] chunking {frameJson.Length}-char frame → {frames.Count} board_chunk frame(s)");
        try
        {
            for (int i = 0; i < frames.Count; i++)
            {
                if (_state != WebSocketState.Open) break;
                ct.ThrowIfCancellationRequested();
                await WaitForDrainAsync(ct);
                try { _send(frames[i]); }
                catch (Exception ex) { Logger.Log($"[Rtc] board_chunk send failed at seq={i}: {ex.Message}"); break; }
            }
        }
        catch (OperationCanceledException)
        {
            Logger.Log("[Rtc] board_chunk send cancelled (session closing)");
        }
    }

    /// <summary>
    /// Backpressure gate shared by the chunked send paths: polls the DataChannel's bufferedAmount and
    /// yields while it sits above the high-water mark, up to a per-frame budget (then sends anyway —
    /// a wedged SCTP queue will surface as a channel close, not a silent stall).
    /// </summary>
    private async Task WaitForDrainAsync(CancellationToken ct)
    {
        if (_bufferedAmount is null) return;
        int waited = 0;
        while (VoiceFraming.ShouldYield(_bufferedAmount()) && waited < BackpressureMaxWaitMs &&
               _state == WebSocketState.Open)
        {
            await Task.Delay(BackpressureCheckIntervalMs, ct);
            waited += BackpressureCheckIntervalMs;
        }
        if (waited >= BackpressureMaxWaitMs)
            Logger.Log("[Rtc] backpressure wait timed out — sending anyway");
    }

    /// <summary>
    /// Splits an audio JSON message into audio_chunk frames and sends them with backpressure.
    /// Parses the b64 and mime fields from the existing {t:"audio",...} message and re-encodes
    /// as a sequence of {t:"audio_chunk", seq, last, b, fmt} frames.
    /// Swallows OperationCanceledException (voice_cancel barge-in) — the caller must not throw.
    /// </summary>
    private async Task SendChunkedAudioAsync(string audioJson, CancellationToken ct)
    {
        // Parse the existing audio message to extract b64+mime.
        string b64 = "";
        string fmt = "audio/wav";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(audioJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("b64", out var b)) b64 = b.GetString() ?? "";
            if (root.TryGetProperty("mime", out var m)) fmt = m.GetString() ?? "audio/wav";
        }
        catch (Exception ex)
        {
            Logger.Log($"[Rtc] audio chunk parse failed — sending raw: {ex.Message}");
            try { _send(audioJson); } catch { }
            return;
        }

        var frames = VoiceFraming.ChunkAudio(b64, fmt);
        Logger.Log($"[Rtc] chunking audio: {b64.Length} b64 chars → {frames.Count} frame(s)");

        try
        {
            for (int i = 0; i < frames.Count; i++)
            {
                if (_state != WebSocketState.Open) break;
                ct.ThrowIfCancellationRequested();
                await WaitForDrainAsync(ct); // backpressure: wait while the DataChannel is backed up
                try { _send(frames[i]); }
                catch (Exception ex) { Logger.Log($"[Rtc] audio chunk send failed at seq={i}: {ex.Message}"); break; }
            }
        }
        catch (OperationCanceledException)
        {
            Logger.Log("[Rtc] audio chunk send cancelled (voice_cancel / barge-in)");
            // Swallow: the phone issued voice_cancel — no more audio is expected.
        }
    }

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
        CancellationToken cancellationToken)
    {
        MarkClosed();
        return Task.CompletedTask;
    }

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
        CancellationToken cancellationToken)
    {
        MarkClosed();
        return Task.CompletedTask;
    }

    public override void Abort() => MarkClosed();

    public override void Dispose()
    {
        MarkClosed();
        _available.Dispose();
        try { _audioCts.Cancel(); } catch { }
        try { _audioCts.Dispose(); } catch { }
    }
}
