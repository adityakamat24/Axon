using System.Net.Http;
using System.Text;
using System.Text.Json;
using Axon.Core;
using SIPSorcery.Net;

namespace Axon;

/// <summary>
/// Manages the SIPSorcery RTCPeerConnection for the WebRTC phone transport.
///
/// ROLE: PC is the ANSWERER (phone sends the offer).
///
/// ICE servers: stun:stun.l.google.com:19302 + stun:stun.cloudflare.com:3478, plus any TURN
/// servers configured in AppSettings.RemoteRtcTurnServers (a JSON array of RTCIceServer objects;
/// default empty — pure STUN).
///
/// IDLE COST: The RTCPeerConnection is created LAZILY when PeerJoined is raised by the signaling
/// client.  While idle (no peer) there are no ICE agents, no STUN queries, no background threads.
/// One phone peer at a time: a new offer from a new peer tears down the previous connection.
///
/// DataChannel label: "axon"
///
/// TEARDOWN: on peer-left, connection failure, or disposal, the peer connection is closed and
/// disposed.  RtcSessionBridge is notified via DataChannelClosed.
/// </summary>
public sealed class RtcPeerHost : IAsyncDisposable
{
    private readonly RtcSignalingClient _signaling;
    private readonly AppSettings _settings;
    private RTCPeerConnection? _pc;
    private RTCDataChannel? _dc;
    private readonly SemaphoreSlim _pcGate = new(1, 1);

    // ── Events consumed by RtcSessionBridge ──────────────────────────────────

    /// <summary>
    /// A DataChannel text frame arrived from the phone.
    /// Fires on the SIPSorcery receive thread — the handler must be non-blocking.
    /// </summary>
    public event Action<string>? DataChannelMessage;

    /// <summary>The DataChannel opened and the connection is ready for frames.</summary>
    public event Action? DataChannelOpened;

    /// <summary>The DataChannel closed (peer disconnected, ICE failure, or disposal).</summary>
    public event Action? DataChannelClosed;

    public RtcPeerHost(RtcSignalingClient signaling, AppSettings settings)
    {
        _signaling = signaling ?? throw new ArgumentNullException(nameof(signaling));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        _signaling.PeerJoined += OnPeerJoined;
        _signaling.PeerLeft += OnPeerLeft;
        _signaling.SignalingPayloadReceived += OnSignalingPayload;
    }

    // ── Outbound DataChannel send ────────────────────────────────────────────

    /// <summary>
    /// Returns the DataChannel's bufferedAmount (bytes queued but not yet delivered to the network).
    /// Zero when the channel is not open.  Used by DataChannelWebSocket for backpressure.
    /// </summary>
    public long BufferedAmount
    {
        get
        {
            try { return (long)(_dc?.bufferedAmount ?? 0UL); }
            catch { return 0; }
        }
    }

    /// <summary>
    /// Sends a text frame on the DataChannel.  No-op if the channel is not open.
    /// The hard-drop limit is raised to 64 KB so individual audio_chunk frames (≤16 KB base64 + envelope)
    /// pass through; genuinely oversized single-shot frames are still dropped with a warning.
    /// </summary>
    public void Send(string text)
    {
        var dc = _dc;
        if (dc == null || dc.readyState != RTCDataChannelState.open) return;
        // 64 KB — comfortably above any single VoiceFraming chunk (~16 KB) but still guards against
        // accidentally sending a whole un-chunked audio blob.
        if (System.Text.Encoding.UTF8.GetByteCount(text) > 65536)
        {
            Logger.Log("[Rtc] dropping oversized frame (>64KB) — audio should be chunked before send");
            return;
        }
        try { dc.send(text); }
        catch (Exception ex) { Logger.Log($"[Rtc] DataChannel send failed: {ex.Message}"); }
    }

    /// <summary>
    /// Forcibly tears down the current peer connection (closes the DataChannel and the RTCPeerConnection).
    /// Used by <see cref="RtcSessionBridge"/> to FAIL CLOSED when the phone's first-frame bearer does not
    /// authenticate — the unauthenticated peer must be dropped, not left attached. A reconnecting paired phone
    /// is handled normally by the offer/peer-joined path. Best-effort and non-blocking.
    /// </summary>
    public void DisconnectPeer()
    {
        _ = Task.Run(async () =>
        {
            await _pcGate.WaitAsync();
            try { if (_pc is { } pc) TeardownPeer(pc); }
            finally { _pcGate.Release(); }
        });
    }

    // ── Signaling event handlers ─────────────────────────────────────────────

    private void OnPeerJoined()
    {
        // Lazily create the peer connection when a peer shows up.  This keeps idle cost ~zero.
        _ = Task.Run(async () =>
        {
            await _pcGate.WaitAsync();
            try
            {
                // Tear down any previous peer (new offer = new peer).
                if (_pc is { } old) TeardownPeer(old);

                // Fetch short-lived TURN credentials from the relay so the connection can traverse
                // symmetric NAT / CGNAT (cellular). Falls back to STUN-only if TURN is unconfigured.
                var turn = await FetchTurnServersAsync();
                _pc = CreatePeerConnection(turn);
                Logger.Log($"[Rtc] peer connection created ({turn.Count} TURN url(s)), awaiting offer");
            }
            catch (Exception ex)
            {
                Logger.Log($"[Rtc] peer setup failed: {ex.Message}");
            }
            finally
            {
                _pcGate.Release();
            }
        });
    }

    private void OnPeerLeft()
    {
        Logger.Log("[Rtc] peer left");
        _ = Task.Run(async () =>
        {
            await _pcGate.WaitAsync();
            try { if (_pc is { } pc) TeardownPeer(pc); }
            finally { _pcGate.Release(); }
        });
    }

    private void OnSignalingPayload(string innerJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(innerJson);
            string? kind = doc.RootElement.GetProperty("kind").GetString();
            switch (kind)
            {
                case "sdp":
                    HandleRemoteSdp(doc.RootElement);
                    break;
                case "ice":
                    HandleRemoteIce(doc.RootElement);
                    break;
                default:
                    Logger.Log($"[Rtc] unknown signaling kind: {kind}");
                    break;
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[Rtc] signaling payload error: {ex.Message}");
        }
    }

    // ── SDP / ICE handling ───────────────────────────────────────────────────

    private void HandleRemoteSdp(JsonElement el)
    {
        string? type = el.GetProperty("type").GetString();
        string? sdp = el.GetProperty("sdp").GetString();
        if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(sdp)) return;
        if (type != "offer") return; // we are the ANSWERER; only offers are expected.

        _ = Task.Run(async () =>
        {
            try
            {
                // The peer connection is created on peer-joined, possibly CONCURRENTLY with this offer (the
                // phone sends its offer the instant it joins). WAIT for it rather than dropping the offer:
                // the offerer never re-sends, so a dropped offer hangs the handshake on "pairing" forever.
                RTCPeerConnection? pc = _pc;
                for (int i = 0; i < 100 && pc == null; i++) { await Task.Delay(20); pc = _pc; }
                if (pc == null) { Logger.Log("[Rtc] offer received but peer connection never came up - ignoring"); return; }

                var offer = new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = sdp };
                var result = pc.setRemoteDescription(offer);
                if (result != SetDescriptionResultEnum.OK) { Logger.Log($"[Rtc] setRemoteDescription failed: {result}"); return; }

                var answer = pc.createAnswer(null);
                await pc.setLocalDescription(answer);
                Logger.Log("[Rtc] answer created, sending to peer");

                string answerJson = JsonSerializer.Serialize(new { kind = "sdp", type = "answer", sdp = answer.sdp });
                await _signaling.SendBlobAsync(answerJson);
            }
            catch (Exception ex)
            {
                Logger.Log($"[Rtc] answer creation failed: {ex.Message}");
            }
        });
    }

    private void HandleRemoteIce(JsonElement el)
    {
        var pc = _pc;
        if (pc == null) return;
        try
        {
            string? candidate = el.TryGetProperty("candidate", out var cv) ? cv.GetString() : null;
            string? sdpMid = el.TryGetProperty("sdpMid", out var mv) ? mv.GetString() : null;
            ushort sdpMLineIndex = el.TryGetProperty("sdpMLineIndex", out var lv)
                ? (ushort)lv.GetUInt16()
                : (ushort)0;

            if (string.IsNullOrEmpty(candidate)) return;

            var init = new RTCIceCandidateInit
            {
                candidate = candidate,
                sdpMid = sdpMid ?? "0",
                sdpMLineIndex = sdpMLineIndex,
            };
            pc.addIceCandidate(init);
        }
        catch (Exception ex)
        {
            Logger.Log($"[Rtc] ICE candidate error: {ex.Message}");
        }
    }

    // ── Peer connection factory ──────────────────────────────────────────────

    private RTCPeerConnection CreatePeerConnection(List<RTCIceServer> dynamicTurn)
    {
        var iceServers = new List<RTCIceServer>
        {
            new() { urls = "stun:stun.l.google.com:19302" },
            new() { urls = "stun:stun.cloudflare.com:3478" },
        };

        // Static TURN seam: RemoteRtcTurnServers is a JSON array of {urls, username, credential}
        // objects (default empty). Then append the dynamic, short-lived TURN creds fetched from the relay.
        AppendTurnServers(iceServers);
        if (dynamicTurn != null) iceServers.AddRange(dynamicTurn);

        var config = new RTCConfiguration { iceServers = iceServers };
        var pc = new RTCPeerConnection(config);

        // Answerer receives the offerer's 'axon' channel here (creating our own made two unlinked channels).
        pc.ondatachannel += dc => { _dc = dc; WireDataChannel(_dc); Logger.Log("[Rtc] data channel received from peer"); };

        // Wire local ICE candidates → seal and forward to peer.
        pc.onicecandidate += candidate =>
        {
            if (candidate == null) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    string iceJson = JsonSerializer.Serialize(new
                    {
                        kind = "ice",
                        candidate = candidate.candidate,
                        sdpMid = candidate.sdpMid,
                        sdpMLineIndex = candidate.sdpMLineIndex,
                    });
                    await _signaling.SendBlobAsync(iceJson);
                }
                catch (Exception ex) { Logger.Log($"[Rtc] ICE send failed: {ex.Message}"); }
            });
        };

        pc.onconnectionstatechange += state =>
        {
            Logger.Log($"[Rtc] connection state: {state}");
            if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
            {
                _ = Task.Run(async () =>
                {
                    await _pcGate.WaitAsync();
                    try { if (_pc == pc) TeardownPeer(pc); }
                    finally { _pcGate.Release(); }
                });
            }
        };

        return pc;
    }

    private void WireDataChannel(RTCDataChannel dc)
    {
        dc.onopen += () =>
        {
            Logger.Log("[Rtc] DataChannel open");
            DataChannelOpened?.Invoke();
        };

        dc.onclose += () =>
        {
            Logger.Log("[Rtc] DataChannel closed");
            DataChannelClosed?.Invoke();
        };

        dc.onerror += err => Logger.Log($"[Rtc] DataChannel error: {err}");

        if (dc.readyState == RTCDataChannelState.open) { Logger.Log("[Rtc] DataChannel already open on wire"); DataChannelOpened?.Invoke(); }

        dc.onmessage += (channel, protocol, data) =>
        {
            if (data == null || data.Length == 0) return;
            try
            {
                string text = Encoding.UTF8.GetString(data);
                DataChannelMessage?.Invoke(text);
            }
            catch (Exception ex) { Logger.Log($"[Rtc] DataChannel message decode error: {ex.Message}"); }
        };
    }

    private void TeardownPeer(RTCPeerConnection pc)
    {
        if (ReferenceEquals(_pc, pc))
        {
            _dc = null;
            _pc = null;
        }
        try { pc.Close("teardown"); } catch { }
        try { pc.Dispose(); } catch { }
        DataChannelClosed?.Invoke();
    }

    // Shared HTTP client for fetching ephemeral TURN credentials from the relay's /turn endpoint.
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private List<RTCIceServer>? _turnCache;
    private DateTime _turnCacheAt;

    /// <summary>
    /// Fetches short-lived TURN ICE servers from the relay (<c>https://&lt;host&gt;/turn?h=&lt;codeHash&gt;</c>).
    /// The relay mints them with the TURN API token (a Worker secret) — the PC never holds that secret.
    /// Cached for an hour (creds TTL is 24h). Returns an empty list (STUN-only) on any failure.
    /// </summary>
    private async Task<List<RTCIceServer>> FetchTurnServersAsync()
    {
        if (_turnCache != null && DateTime.UtcNow - _turnCacheAt < TimeSpan.FromHours(1)) return _turnCache;

        var result = new List<RTCIceServer>();
        try
        {
            string? signaling = _settings.RemoteSignalingUrl;
            string? code = _settings.RemotePairingCode;
            if (string.IsNullOrWhiteSpace(signaling) || string.IsNullOrWhiteSpace(code)) return result;

            // wss://host[/...] -> https://host ; ws://host -> http://host
            var u = new Uri(signaling.Replace("wss://", "https://").Replace("ws://", "http://"));
            string turnUrl = $"{u.Scheme}://{u.Authority}/turn?h={RtcPairing.CodeHash(code)}";

            using var resp = await _http.GetAsync(turnUrl);
            if (!resp.IsSuccessStatusCode) { Logger.Log($"[Rtc] TURN fetch HTTP {(int)resp.StatusCode} (STUN-only)"); return result; }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("iceServers", out var ice))
            {
                if (ice.ValueKind == JsonValueKind.Object) AddIceServerObject(ice, result);
                else if (ice.ValueKind == JsonValueKind.Array)
                    foreach (var item in ice.EnumerateArray()) AddIceServerObject(item, result);
            }
        }
        catch (Exception ex) { Logger.Log($"[Rtc] TURN fetch failed (STUN-only): {ex.Message}"); }

        if (result.Count > 0) { _turnCache = result; _turnCacheAt = DateTime.UtcNow; }
        return result;
    }

    /// <summary>Expands one Cloudflare iceServers object ({urls:[...]|"...", username, credential}) into RTCIceServer entries.</summary>
    private static void AddIceServerObject(JsonElement obj, List<RTCIceServer> servers)
    {
        if (!obj.TryGetProperty("urls", out var urls)) return;
        string? username = obj.TryGetProperty("username", out var un) ? un.GetString() : null;
        string? credential = obj.TryGetProperty("credential", out var cr) ? cr.GetString() : null;

        var urlList = new List<string>();
        if (urls.ValueKind == JsonValueKind.String) { if (urls.GetString() is { } s) urlList.Add(s); }
        else if (urls.ValueKind == JsonValueKind.Array)
            foreach (var item in urls.EnumerateArray()) if (item.GetString() is { } s) urlList.Add(s);

        foreach (var url in urlList)
        {
            var srv = new RTCIceServer { urls = url };
            if (!string.IsNullOrEmpty(username)) srv.username = username;
            if (!string.IsNullOrEmpty(credential)) srv.credential = credential;
            servers.Add(srv);
        }
    }

    private void AppendTurnServers(List<RTCIceServer> servers)
    {
        try
        {
            string? json = _settings.RemoteRtcTurnServers;
            if (string.IsNullOrWhiteSpace(json)) return;
            var list = JsonSerializer.Deserialize<List<TurnServerEntry>>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (list == null) return;
            foreach (var entry in list)
            {
                if (string.IsNullOrWhiteSpace(entry.Urls)) continue;
                var server = new RTCIceServer { urls = entry.Urls };
                if (!string.IsNullOrEmpty(entry.Username)) server.username = entry.Username;
                if (!string.IsNullOrEmpty(entry.Credential)) server.credential = entry.Credential;
                servers.Add(server);
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[Rtc] TURN config parse failed (ignored): {ex.Message}");
        }
    }

    private sealed class TurnServerEntry
    {
        public string? Urls { get; set; }
        public string? Username { get; set; }
        public string? Credential { get; set; }
    }

    public async ValueTask DisposeAsync()
    {
        _signaling.PeerJoined -= OnPeerJoined;
        _signaling.PeerLeft -= OnPeerLeft;
        _signaling.SignalingPayloadReceived -= OnSignalingPayload;

        await _pcGate.WaitAsync();
        try
        {
            if (_pc is { } pc) TeardownPeer(pc);
        }
        finally
        {
            _pcGate.Release();
            _pcGate.Dispose();
        }
    }
}
