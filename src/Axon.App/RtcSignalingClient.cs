/*
 * RtcSignalingClient.cs  —  Axon WebRTC Signaling Relay Client
 * =============================================================
 *
 * SIGNALING PROTOCOL SPECIFICATION
 * ----------------------------------
 * Version: axon-rtc-v1
 *
 * This document is the NORMATIVE spec for both the relay server and the phone's web app.
 *
 * CHANNEL URL
 *   wss://<host>/pair/<codeHash>
 *   where codeHash = lowercase hex SHA-256(UTF-8(rawPairingCode))
 *   The relay does NOT need the raw code — it routes by codeHash only.
 *   The raw code never travels over the wire in plaintext.
 *
 * AUTHENTICATION
 *   The relay is a dumb transparent relay.  It does NOT authenticate clients beyond
 *   requiring them to know the codeHash (guessing 256-bit = infeasible).  All payloads
 *   the relay forwards are AES-256-GCM sealed under the signaling key derived from the
 *   raw pairing code (see RtcPairing.DeriveSignalingKey).  The relay sees only opaque
 *   base64 blobs; it cannot decrypt or tamper with SDP/ICE.
 *
 * MESSAGE FORMAT (all WebSocket TEXT frames carry a single JSON object)
 *
 * Client → Relay:
 *   { "t": "blob", "b": "<base64(sealed-payload)>" }
 *     Sealed payload = AES-256-GCM(signalingKey, UTF-8(innerJson))
 *     innerJson is one of:
 *       { "kind": "sdp",  "type": "offer"|"answer", "sdp": "<sdpString>" }
 *       { "kind": "ice",  "candidate": "<sdp-candidate>", "sdpMid": "<mid>",
 *         "sdpMLineIndex": <index> }
 *
 * Relay → Client (control messages, NOT forwarded payload):
 *   { "t": "peer-joined" }   — the other party connected to the channel
 *   { "t": "peer-left"  }   — the other party disconnected
 *   { "t": "blob", "b": "<base64(sealed-payload)>" }  — forwarded from the other party
 *
 * FLOW
 *   1. PC connects, waits.
 *   2. Phone connects → relay sends "peer-joined" to PC.
 *   3. Phone creates RTCPeerConnection offer, seals {kind:"sdp",type:"offer",sdp:...},
 *      sends as blob.
 *   4. PC receives, unseals, calls setRemoteDescription(offer), creates answer,
 *      seals {kind:"sdp",type:"answer",sdp:...}, sends as blob.
 *   5. Both sides exchange ICE candidates as blob messages (kind:"ice").
 *   6. DTLS handshake completes, DataChannel opens.
 *   7. Phone disconnects → relay sends "peer-left" to PC → PC disposes the peer connection.
 *
 * IDLE COST
 *   When no RemoteSignalingUrl is configured the client is never created (zero cost).
 *   When configured but no peer has joined, the client is a single WebSocket awaiting a
 *   read — one async continuation parked, no threads, no polling loops.
 *   The RTCPeerConnection is created ONLY when a peer-joined message arrives (lazy ICE).
 *   There are no timers or background threads beyond the connected WebSocket's read await.
 *
 * RECONNECT
 *   Exponential backoff: 2s, 4s, 8s, …, capped at 60s.  Resets to 2s after a successful
 *   connect.  Every retry is logged (never a UI popup); the app degrades to LAN-only mode
 *   while disconnected and upgrades silently when the relay reconnects.  A LinkStateChanged
 *   event (Connected / Reconnecting-with-down-since-timestamp) lets the App layer reflect the
 *   PC-side outage passively (tray tooltip + a single debounced balloon after 60s continuously
 *   down) instead of the outage being invisible except in the log.
 *
 * SECURITY NOTES
 *   - The relay sees codeHash (not the code), opaque blobs, and connection metadata only.
 *   - SDP / ICE are always sealed.  A compromised relay cannot learn candidates or fingerprints.
 *   - The DataChannel itself uses DTLS with certificate pinning (the fingerprint is in the SDP,
 *     which is sealed end-to-end).  The channel is E2E encrypted independent of the relay.
 *   - The app-level bearer token (RemoteProtocol auth handshake) rides INSIDE the DataChannel
 *     as the first frames — the E2E DTLS does NOT skip the app-level token check.
 */

using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>The signaling socket's coarse connectivity state, surfaced to the tray (never the raw retry cadence).</summary>
public enum RtcLinkState
{
    /// <summary>The signaling WebSocket is open (peer may or may not have joined yet).</summary>
    Connected,
    /// <summary>The signaling WebSocket is not open; the reconnect loop is retrying with backoff.</summary>
    Reconnecting,
}

/// <summary>
/// A link-state snapshot: <see cref="DownSinceUtc"/> is the timestamp of the FIRST failure in the current
/// outage (preserved across repeated retry attempts, not reset each retry) so a consumer can tell how long
/// the relay has actually been unreachable. Null while <see cref="State"/> is Connected.
/// </summary>
public readonly record struct RtcLinkStatus(RtcLinkState State, DateTime? DownSinceUtc);

/// <summary>Pure transitions for the reconnect loop's link-state bookkeeping (no I/O — easily unit-tested).</summary>
internal static class RtcLinkTransitions
{
    public static RtcLinkStatus OnConnected() => new(RtcLinkState.Connected, null);

    /// <summary>
    /// The connection dropped or failed to establish. Preserves <paramref name="existingDownSinceUtc"/> when
    /// already set (this outage started earlier) so the "down since" timestamp doesn't reset on every retry.
    /// </summary>
    public static RtcLinkStatus OnDisconnected(DateTime? existingDownSinceUtc, DateTime nowUtc) =>
        new(RtcLinkState.Reconnecting, existingDownSinceUtc ?? nowUtc);
}

/// <summary>
/// Debounces the "relay has been down a while" tray balloon: fires at most ONCE per outage, only for a
/// relay that had previously connected successfully at least once (a relay that has never connected — e.g.
/// misconfigured from install — has no healthy baseline to alarm about; it stays as quiet as the "unconfigured"
/// case). Resets the moment the link reports Connected again. Pure (no I/O, no timers) — the caller supplies
/// "now" so this is exercised deterministically in tests.
/// </summary>
internal sealed class RelayDownNotifier
{
    private bool _everConnected;
    private bool _notified;

    /// <summary>
    /// Feed every link-state transition through here. Returns true exactly once per outage, the moment the
    /// outage has lasted &gt;= <paramref name="threshold"/> since it began.
    /// </summary>
    public bool Observe(RtcLinkStatus status, DateTime nowUtc, TimeSpan threshold)
    {
        if (status.State == RtcLinkState.Connected)
        {
            _everConnected = true;
            _notified = false;
            return false;
        }
        if (!_everConnected) return false; // never had a healthy baseline — stay silent
        if (_notified) return false; // already notified for this outage
        if (status.DownSinceUtc is not { } since) return false;
        if (nowUtc - since < threshold) return false;
        _notified = true;
        return true;
    }
}

/// <summary>
/// Connects to the signaling relay, exchanges sealed SDP/ICE blobs with the phone,
/// and exposes events that <see cref="RtcPeerHost"/> consumes to complete the WebRTC handshake.
///
/// IDLE: when no peer is present, this class is a single WebSocket read-await — no polling loops,
/// no parked threads, near-zero CPU and memory cost.  The RTCPeerConnection is created lazily in
/// RtcPeerHost when we receive a peer-joined notification.
/// </summary>
public sealed class RtcSignalingClient : IAsyncDisposable
{
    private readonly string _signalingUrl;
    private readonly string _rawCode;
    private readonly CancellationTokenSource _cts = new();
    private ClientWebSocket? _ws;
    private int _backoffMs = 2_000;
    private DateTime? _downSinceUtc;

    // Maximum backoff between reconnect attempts (60 s).
    private const int MaxBackoffMs = 60_000;

    // DoS guard: cap a single reassembled signaling TEXT message (256 KB). Signaling frames (sealed SDP/ICE
    // blobs + control messages) are well under this; without the cap a relay/peer streaming an endless non-final
    // message would grow the assembly buffer unbounded. On overflow we reset the connection (drop + reconnect).
    internal const int MaxSignalingMessageBytes = 256 * 1024;

    // ── Events consumed by RtcPeerHost ──────────────────────────────────────
    // All events fire on the read-loop Task (no Dispatcher thread required).

    /// <summary>The other party connected to the relay channel.</summary>
    public event Action? PeerJoined;

    /// <summary>The other party disconnected.</summary>
    public event Action? PeerLeft;

    /// <summary>
    /// A sealed SDP or ICE message was received and unsealed.
    /// Payload is the raw inner JSON string (kind + sdp/candidate fields).
    /// </summary>
    public event Action<string>? SignalingPayloadReceived;

    /// <summary>
    /// Fires whenever the signaling socket's coarse connectivity changes (connected / reconnecting, with
    /// a stable "down since" timestamp for the latter). Consumed by App to drive a passive tray tooltip +
    /// a single debounced "relay has been down a while" balloon — never per-retry spam. Fires on the
    /// reconnect-loop task (no Dispatcher thread required); consumers must marshal to the UI themselves.
    /// </summary>
    public event Action<RtcLinkStatus>? LinkStateChanged;

    public RtcSignalingClient(string signalingUrl, string rawCode)
    {
        if (string.IsNullOrWhiteSpace(signalingUrl))
            throw new ArgumentException("Signaling URL required.", nameof(signalingUrl));
        _signalingUrl = signalingUrl.TrimEnd('/');
        _rawCode = rawCode ?? throw new ArgumentNullException(nameof(rawCode));
    }

    // ── Public API ──────────────────────────────────────────────────────────

    /// <summary>
    /// Starts the reconnect loop in the background.  Returns immediately (fire-and-forget semantics;
    /// the caller wraps in try/catch).  Never throws.
    /// </summary>
    public void Start() => _ = Task.Run(() => RunLoopAsync(_cts.Token));

    /// <summary>
    /// Seals <paramref name="innerJson"/> and sends it to the relay as a blob message.
    /// No-op if not connected.
    /// </summary>
    public async Task SendBlobAsync(string innerJson, CancellationToken ct = default)
    {
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open) return;
        try
        {
            byte[] sealed_ = RtcPairing.SealSignaling(_rawCode, innerJson);
            string b64 = Convert.ToBase64String(sealed_);
            string frame = JsonSerializer.Serialize(new { t = "blob", b = b64 });
            byte[] bytes = Encoding.UTF8.GetBytes(frame);
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        catch (Exception ex)
        {
            Logger.Log($"[Rtc] send failed: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        var ws = _ws;
        if (ws != null)
        {
            try
            {
                using var graceCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "dispose", graceCts.Token);
            }
            catch { }
            ws.Dispose();
            _ws = null;
        }
        _cts.Dispose();
    }

    // ── Internal reconnect loop ─────────────────────────────────────────────

    private async Task RunLoopAsync(CancellationToken ct)
    {
        string codeHash = RtcPairing.CodeHash(_rawCode);
        // role=pc: the relay rendezvous keys by role so a PC reconnect replaces only the stale PC
        // socket (never the phone) and self-heals a zombie slot. The phone connects with ?r=ph.
        string wsUrl = $"{_signalingUrl}/pair/{codeHash}?r=pc";

        while (!ct.IsCancellationRequested)
        {
            var ws = new ClientWebSocket();
            _ws = ws;
            try
            {
                await ws.ConnectAsync(new Uri(wsUrl), ct);
                Logger.Log($"[Rtc] signaling connected: {wsUrl}");
                _backoffMs = 2_000; // reset on successful connect
                RaiseLinkState(RtcLinkTransitions.OnConnected());
                await ReadLoopAsync(ws, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.Log($"[Rtc] signaling error: {ex.Message} — reconnecting in {_backoffMs / 1000}s");
            }
            finally
            {
                _ws = null;
                try { ws.Dispose(); } catch { }
            }

            if (ct.IsCancellationRequested) break;
            RaiseLinkState(RtcLinkTransitions.OnDisconnected(_downSinceUtc, DateTime.UtcNow));
            try { await Task.Delay(_backoffMs, ct); } catch (OperationCanceledException) { break; }
            _backoffMs = Math.Min(_backoffMs * 2, MaxBackoffMs);
        }
    }

    /// <summary>Records the new status (for the next transition's "down since" bookkeeping) and raises the event.</summary>
    private void RaiseLinkState(RtcLinkStatus status)
    {
        _downSinceUtc = status.DownSinceUtc;
        LinkStateChanged?.Invoke(status);
    }

    private async Task ReadLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var assembly = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            WebSocketReceiveResult r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) break;
            assembly.Write(buffer, 0, r.Count);
            // DoS guard: bound the cross-fragment reassembly so an endless non-final message can't exhaust memory.
            if (assembly.Length > MaxSignalingMessageBytes)
            {
                Logger.Log($"[Rtc] signaling frame exceeded {MaxSignalingMessageBytes} bytes — dropping + reconnecting");
                break; // closes this connection; the outer loop reconnects with backoff
            }
            if (!r.EndOfMessage) continue;

            string json = Encoding.UTF8.GetString(assembly.ToArray());
            assembly.SetLength(0);
            HandleFrame(json);
        }
    }

    private void HandleFrame(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            string? t = doc.RootElement.GetProperty("t").GetString();
            switch (t)
            {
                case "peer-joined":
                    Logger.Log("[Rtc] peer-joined");
                    PeerJoined?.Invoke();
                    break;

                case "peer-left":
                    Logger.Log("[Rtc] peer-left");
                    PeerLeft?.Invoke();
                    break;

                case "blob":
                    string? b64 = doc.RootElement.GetProperty("b").GetString();
                    if (string.IsNullOrEmpty(b64)) return;
                    byte[] sealed_ = Convert.FromBase64String(b64);
                    string? payload = Unseal(sealed_);
                    if (payload == null)
                    {
                        Logger.Log("[Rtc] blob: authentication failed (tampered or wrong key)");
                        return;
                    }
                    SignalingPayloadReceived?.Invoke(payload);
                    break;
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[Rtc] frame parse error: {ex.Message}");
        }
    }

    private string? Unseal(byte[] sealed_)
    {
        byte[] key = RtcPairing.DeriveSignalingKey(_rawCode);
        byte[]? plain = RtcPairing.Open(key, sealed_);
        if (plain == null) return null;
        try { return Encoding.UTF8.GetString(plain); }
        catch { return null; }
    }
}
