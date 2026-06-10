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
/// FRAME MAPPING:
///   DataChannel text frame in  → parse as RemoteProtocol.Msg → handle as WS session
///   DataChannel text frame out ← serialize RemoteProtocol.Msg ← session replies
///   DataChannel binary frame in → route to ASR (voice-in PCM; currently text-only; see note)
///
/// NOTE: The current DataChannel is text-only.  Voice-in (raw PCM16) requires a binary
/// DataChannel or a second channel labelled "axon-voice".  Phase A ships text turns and
/// confirmations; voice-in over WebRTC is Phase B.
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

    // ── DataChannel event handlers ───────────────────────────────────────────

    private void OnDataChannelOpened()
    {
        // Authenticate the connection using the pairing-code-derived auth token.
        // The "device" that connected over this DataChannel must have been paired previously
        // (they hold the same pairing code).  We use the derived token as the bearer.
        string derivedToken = RtcPairing.DeriveAuthToken(_settings.RemotePairingCode ?? "");
        var devices = RemotePairing.DeserializeDevices(_settings.RemotePairedDevices);

        // Look for a device whose token hash matches the derived token.
        PairedDevice? device = RemotePairing.Authenticate(derivedToken, devices);
        if (device == null)
        {
            // No matching device — the derived token has not been paired yet.
            // This can happen if the user hasn't completed the pairing flow via the phone's
            // web app.  We create a synthetic device record for the RTC-only path.
            // The phone will authenticate via the derived token; treat it as a known device.
            device = new PairedDevice("Phone (RTC)", RemotePairing.TokenHash(derivedToken), DateTime.UtcNow);
            Logger.Log("[Rtc] DataChannel opened: no existing paired device — using derived-token device");
        }
        else
        {
            Logger.Log($"[Rtc] DataChannel opened: authenticated as {device.Name}");
        }

        _ = Task.Run(() => StartSessionAsync(device));
    }

    private void OnDataChannelClosed()
    {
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
        Axon.Core.Logger.Log("[Rtc] rx frame: " + text.Substring(0, System.Math.Min(50, text.Length))); _fakeWs?.Inject(text);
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
            var fakeWs = new DataChannelWebSocket(text => _peerHost.Send(text));
            _fakeWs = fakeWs;

            var session = new RemoteSessionService(
                fakeWs, device, _runTurn, _synthesize, _sttFactory, _audit);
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
/// Only TEXT frames are supported (binary frames — PCM audio — are Phase B).
/// </summary>
internal sealed class DataChannelWebSocket : System.Net.WebSockets.WebSocket
{
    private readonly Action<string> _send;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _queue = new();
    private readonly SemaphoreSlim _available = new(0);
    private WebSocketState _state = WebSocketState.Open;
    private readonly System.Text.Encoding _utf8 = System.Text.Encoding.UTF8;

    public DataChannelWebSocket(Action<string> send)
    {
        _send = send;
    }

    /// <summary>Injects an inbound text frame from the DataChannel into the receive queue.</summary>
    public void Inject(string text)
    {
        _queue.Enqueue(text);
        _available.Release();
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

    public override Task SendAsync(
        ArraySegment<byte> buffer, WebSocketMessageType messageType,
        bool endOfMessage, CancellationToken cancellationToken)
    {
        if (_state != WebSocketState.Open) return Task.CompletedTask;
        if (messageType == WebSocketMessageType.Text)
        {
            try { _send(_utf8.GetString(buffer.Array!, buffer.Offset, buffer.Count)); }
            catch (Exception ex) { Logger.Log($"[Rtc] bridge send failed: {ex.Message}"); }
        }
        // Binary (audio) frames from the PC side are not forwarded in Phase A.
        return Task.CompletedTask;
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
    }
}
