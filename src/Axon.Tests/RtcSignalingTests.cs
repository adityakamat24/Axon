using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Offline tests for the signaling client protocol framing and the DataChannel↔RemoteSessionService bridge.
/// All tests use fakes — no real network, no SIPSorcery, no live relay.
/// </summary>
public sealed class RtcSignalingFramingTests
{
    // ── Signaling frame construction ─────────────────────────────────────────

    [Fact]
    public void SignalingBlobFrame_HasCorrectShape()
    {
        string code = RtcPairing.GenerateCode();
        string innerJson = JsonSerializer.Serialize(new { kind = "sdp", type = "offer", sdp = "v=0" });

        byte[] sealed_ = RtcPairing.SealSignaling(code, innerJson);
        string b64 = Convert.ToBase64String(sealed_);

        // The frame clients send: {"t":"blob","b":"<base64>"}
        string frame = JsonSerializer.Serialize(new { t = "blob", b = b64 });
        using var doc = JsonDocument.Parse(frame);
        Assert.Equal("blob", doc.RootElement.GetProperty("t").GetString());
        Assert.Equal(b64, doc.RootElement.GetProperty("b").GetString());
    }

    [Fact]
    public void SealedBlob_RoundtripsViaParse()
    {
        string code = RtcPairing.GenerateCode();
        string original = "{\"kind\":\"ice\",\"candidate\":\"candidate:1 ...\"}";
        byte[] sealed_ = RtcPairing.SealSignaling(code, original);

        // Simulate relay forwarding the blob back
        string b64 = Convert.ToBase64String(sealed_);
        byte[] received = Convert.FromBase64String(b64);

        byte[] key = RtcPairing.DeriveSignalingKey(code);
        byte[]? plain = RtcPairing.Open(key, received);
        Assert.NotNull(plain);
        Assert.Equal(original, Encoding.UTF8.GetString(plain!));
    }

    [Fact]
    public void PeerJoined_MessageKind_IsRecognized()
    {
        // The relay sends {"t":"peer-joined"} — verify JSON roundtrip
        string frame = JsonSerializer.Serialize(new { t = "peer-joined" });
        using var doc = JsonDocument.Parse(frame);
        Assert.Equal("peer-joined", doc.RootElement.GetProperty("t").GetString());
    }

    [Fact]
    public void PeerLeft_MessageKind_IsRecognized()
    {
        string frame = JsonSerializer.Serialize(new { t = "peer-left" });
        using var doc = JsonDocument.Parse(frame);
        Assert.Equal("peer-left", doc.RootElement.GetProperty("t").GetString());
    }

    [Fact]
    public void SdpPayload_FieldsMatch_Spec()
    {
        // Verify the inner JSON schema for an SDP message
        var sdpMsg = new { kind = "sdp", type = "offer", sdp = "v=0\r\no=...\r\n" };
        string json = JsonSerializer.Serialize(sdpMsg);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("sdp", doc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("offer", doc.RootElement.GetProperty("type").GetString());
        Assert.Contains("v=0", doc.RootElement.GetProperty("sdp").GetString()!);
    }

    [Fact]
    public void IcePayload_FieldsMatch_Spec()
    {
        var iceMsg = new { kind = "ice", candidate = "candidate:1 ...", sdpMid = "0", sdpMLineIndex = 0 };
        string json = JsonSerializer.Serialize(iceMsg);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("ice", doc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("0", doc.RootElement.GetProperty("sdpMid").GetString());
    }
}

/// <summary>
/// Tests for DataChannelWebSocket (the fake WebSocket that bridges DataChannel ↔ RemoteSessionService).
/// </summary>
public sealed class DataChannelWebSocketTests
{
    [Fact]
    public async Task Inject_ThenReceiveAsync_DeliversFrame()
    {
        var sent = new List<string>();
        var ws = new DataChannelWebSocket(text => sent.Add(text));

        ws.Inject("{\"t\":\"ping\"}");

        var buffer = new byte[256];
        var result = await ws.ReceiveAsync(buffer, CancellationToken.None);

        Assert.Equal(WebSocketMessageType.Text, result.MessageType);
        Assert.True(result.EndOfMessage);
        string received = Encoding.UTF8.GetString(buffer, 0, result.Count);
        Assert.Equal("{\"t\":\"ping\"}", received);
    }

    [Fact]
    public async Task SendAsync_TextFrame_ForwardsToDelegate()
    {
        var sent = new List<string>();
        var ws = new DataChannelWebSocket(text => sent.Add(text));

        byte[] payload = Encoding.UTF8.GetBytes("{\"t\":\"pong\"}");
        await ws.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);

        Assert.Single(sent);
        Assert.Equal("{\"t\":\"pong\"}", sent[0]);
    }

    [Fact]
    public async Task SendAsync_BinaryFrame_IsIgnored()
    {
        var sent = new List<string>();
        var ws = new DataChannelWebSocket(text => sent.Add(text));

        byte[] payload = new byte[] { 0x01, 0x02, 0x03 };
        await ws.SendAsync(payload, WebSocketMessageType.Binary, true, CancellationToken.None);

        Assert.Empty(sent); // Phase A: binary (PCM audio) is not forwarded
    }

    [Fact]
    public async Task MarkClosed_CausesReceiveAsync_ToReturnCloseMessage()
    {
        var ws = new DataChannelWebSocket(_ => { });

        // Schedule a close after a tiny delay
        _ = Task.Run(async () =>
        {
            await Task.Delay(20);
            ws.MarkClosed();
        });

        var buffer = new byte[256];
        var result = await ws.ReceiveAsync(buffer, CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
    }

    [Fact]
    public async Task MultipleInjects_AreDeliveredInOrder()
    {
        var ws = new DataChannelWebSocket(_ => { });
        ws.Inject("msg-1");
        ws.Inject("msg-2");
        ws.Inject("msg-3");

        var buf = new byte[256];
        for (int i = 1; i <= 3; i++)
        {
            var r = await ws.ReceiveAsync(buf, CancellationToken.None);
            string s = Encoding.UTF8.GetString(buf, 0, r.Count);
            Assert.Equal($"msg-{i}", s);
        }
    }

    [Fact]
    public void State_IsOpen_Initially()
    {
        var ws = new DataChannelWebSocket(_ => { });
        Assert.Equal(WebSocketState.Open, ws.State);
    }

    [Fact]
    public void State_IsClosed_AfterMarkClosed()
    {
        var ws = new DataChannelWebSocket(_ => { });
        ws.MarkClosed();
        Assert.Equal(WebSocketState.Closed, ws.State);
    }

    [Fact]
    public async Task ReceiveAsync_IsCancellable()
    {
        var ws = new DataChannelWebSocket(_ => { });
        using var cts = new CancellationTokenSource(50);
        var buf = new byte[256];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ws.ReceiveAsync(buf, cts.Token));
    }
}

/// <summary>
/// Tests for AppSettings: new RTC fields are present with correct defaults.
/// </summary>
public sealed class RtcSettingsDefaultsTests
{
    [Fact]
    public void RemoteSignalingUrl_DefaultsToEmpty()
    {
        var s = new AppSettings();
        Assert.Equal("", s.RemoteSignalingUrl);
    }

    [Fact]
    public void EnableRemoteAccess_DefaultsToTrue()
    {
        var s = new AppSettings();
        Assert.True(s.EnableRemoteAccess);
    }

    [Fact]
    public void RemotePairingCode_DefaultsToEmpty()
    {
        var s = new AppSettings();
        Assert.Equal("", s.RemotePairingCode);
    }

    [Fact]
    public void RemoteRtcTurnServers_DefaultsToEmpty()
    {
        var s = new AppSettings();
        Assert.Equal("", s.RemoteRtcTurnServers);
    }

    [Fact]
    public void Settings_RoundTripsNewFields_ViaSaveLoad()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"axon-rtc-test-{Guid.NewGuid():N}.json");
        try
        {
            var s = AppSettings.Load(tempFile); // clean defaults
            s.RemoteSignalingUrl = "wss://relay.example.com";
            s.RemotePairingCode = "TESTCODE123";
            s.EnableRemoteAccess = false;
            s.RemoteRtcTurnServers = "[{\"urls\":\"turn:t.example.com\"}]";
            s.Save(tempFile);

            var loaded = AppSettings.Load(tempFile);
            Assert.Equal("wss://relay.example.com", loaded.RemoteSignalingUrl);
            Assert.Equal("TESTCODE123", loaded.RemotePairingCode);
            Assert.False(loaded.EnableRemoteAccess);
            Assert.Equal("[{\"urls\":\"turn:t.example.com\"}]", loaded.RemoteRtcTurnServers);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }
}

/// <summary>
/// Tests for RtcSignalingClient construction and idle behaviour (no network needed).
/// </summary>
public sealed class RtcSignalingClientTests
{
    [Fact]
    public void Constructor_ThrowsOnEmptyUrl()
    {
        Assert.Throws<ArgumentException>(() =>
            new RtcSignalingClient("", RtcPairing.GenerateCode()));
    }

    [Fact]
    public void Constructor_ThrowsOnNullCode()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new RtcSignalingClient("wss://example.com", null!));
    }

    [Fact]
    public async Task DisposeAsync_CanBeCalledBeforeStart()
    {
        var client = new RtcSignalingClient("wss://example.com", RtcPairing.GenerateCode());
        // Must not throw
        await client.DisposeAsync();
    }

    [Fact]
    public async Task SendBlobAsync_WhenNotConnected_DoesNotThrow()
    {
        var client = new RtcSignalingClient("wss://example.com", RtcPairing.GenerateCode());
        // Not started, no connection — should silently no-op
        await client.SendBlobAsync("{\"kind\":\"sdp\"}");
        await client.DisposeAsync();
    }
}

/// <summary>
/// Pure unit tests for RtcLinkTransitions (the reconnect loop's link-state bookkeeping) and RelayDownNotifier
/// (the "relay down a while" balloon debounce). Both are pure/no-I/O by design specifically so the
/// >60s-single-notification behaviour is exercisable deterministically — see A7 workstream notes.
/// </summary>
public sealed class RtcLinkStateTests
{
    // ── RtcLinkTransitions ───────────────────────────────────────────────────

    [Fact]
    public void OnConnected_HasNoDownSince()
    {
        RtcLinkStatus status = RtcLinkTransitions.OnConnected();
        Assert.Equal(RtcLinkState.Connected, status.State);
        Assert.Null(status.DownSinceUtc);
    }

    [Fact]
    public void OnDisconnected_FirstFailure_StampsNow()
    {
        var now = new DateTime(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        RtcLinkStatus status = RtcLinkTransitions.OnDisconnected(existingDownSinceUtc: null, now);
        Assert.Equal(RtcLinkState.Reconnecting, status.State);
        Assert.Equal(now, status.DownSinceUtc);
    }

    [Fact]
    public void OnDisconnected_RepeatedFailure_PreservesOriginalDownSince()
    {
        // This is the crux of the whole feature: if "down since" reset on every retry, an outage would
        // NEVER be observed as ">= 60s down" because the clock would keep restarting.
        var firstFailure = new DateTime(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        var laterRetry = firstFailure.AddSeconds(45);
        RtcLinkStatus status = RtcLinkTransitions.OnDisconnected(existingDownSinceUtc: firstFailure, laterRetry);
        Assert.Equal(firstFailure, status.DownSinceUtc); // NOT laterRetry
    }

    // ── RelayDownNotifier ────────────────────────────────────────────────────

    [Fact]
    public void Observe_NeverConnected_StaysSilent()
    {
        // A relay that has never connected has no healthy baseline to alarm about (mirrors the "unconfigured
        // relay stays completely silent" contract at the App layer).
        var notifier = new RelayDownNotifier();
        var t0 = new DateTime(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        var status = new RtcLinkStatus(RtcLinkState.Reconnecting, t0);
        Assert.False(notifier.Observe(status, t0.AddMinutes(10), TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void Observe_DownPastThreshold_AfterPriorConnect_Notifies()
    {
        var notifier = new RelayDownNotifier();
        var connectedAt = new DateTime(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(notifier.Observe(new RtcLinkStatus(RtcLinkState.Connected, null), connectedAt, TimeSpan.FromSeconds(60)));

        var downSince = connectedAt.AddMinutes(5);
        var stillDown = downSince.AddSeconds(61);
        bool fired = notifier.Observe(new RtcLinkStatus(RtcLinkState.Reconnecting, downSince), stillDown, TimeSpan.FromSeconds(60));
        Assert.True(fired);
    }

    [Fact]
    public void Observe_DownButUnderThreshold_DoesNotNotify()
    {
        var notifier = new RelayDownNotifier();
        var connectedAt = new DateTime(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        notifier.Observe(new RtcLinkStatus(RtcLinkState.Connected, null), connectedAt, TimeSpan.FromSeconds(60));

        var downSince = connectedAt.AddMinutes(1);
        var stillDown = downSince.AddSeconds(30); // under the 60s threshold
        Assert.False(notifier.Observe(new RtcLinkStatus(RtcLinkState.Reconnecting, downSince), stillDown, TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void Observe_NotifiesAtMostOncePerOutage_NoSpamOnRepeatedRetries()
    {
        var notifier = new RelayDownNotifier();
        var connectedAt = new DateTime(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        notifier.Observe(new RtcLinkStatus(RtcLinkState.Connected, null), connectedAt, TimeSpan.FromSeconds(60));

        var downSince = connectedAt.AddMinutes(1);
        // Simulate the reconnect loop firing Reconnecting repeatedly (once per retry) well past the threshold.
        bool first = notifier.Observe(new RtcLinkStatus(RtcLinkState.Reconnecting, downSince), downSince.AddSeconds(61), TimeSpan.FromSeconds(60));
        bool second = notifier.Observe(new RtcLinkStatus(RtcLinkState.Reconnecting, downSince), downSince.AddSeconds(120), TimeSpan.FromSeconds(60));
        bool third = notifier.Observe(new RtcLinkStatus(RtcLinkState.Reconnecting, downSince), downSince.AddSeconds(180), TimeSpan.FromSeconds(60));

        Assert.True(first);
        Assert.False(second);
        Assert.False(third);
    }

    [Fact]
    public void Observe_ResetsOnReconnect_SoTheNextOutageNotifiesAgain()
    {
        var notifier = new RelayDownNotifier();
        var t0 = new DateTime(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        notifier.Observe(new RtcLinkStatus(RtcLinkState.Connected, null), t0, TimeSpan.FromSeconds(60));

        var downSince1 = t0.AddMinutes(1);
        Assert.True(notifier.Observe(new RtcLinkStatus(RtcLinkState.Reconnecting, downSince1), downSince1.AddSeconds(61), TimeSpan.FromSeconds(60)));

        // Reconnects — the debounce state must clear so a LATER outage notifies again.
        var reconnectAt = downSince1.AddSeconds(70);
        Assert.False(notifier.Observe(new RtcLinkStatus(RtcLinkState.Connected, null), reconnectAt, TimeSpan.FromSeconds(60)));

        var downSince2 = reconnectAt.AddMinutes(2);
        Assert.True(notifier.Observe(new RtcLinkStatus(RtcLinkState.Reconnecting, downSince2), downSince2.AddSeconds(61), TimeSpan.FromSeconds(60)));
    }
}

/// <summary>
/// RtcSessionBridge's desktop-visibility events (PhoneAuthenticated / PhoneAuthRefused) — the "phone sessions
/// are invisible on the desktop" fix. Drives the REAL bridge (wired to a real RtcPeerHost over a never-started,
/// never-connected RtcSignalingClient — no network, no SIPSorcery peer connection is ever created because
/// nothing raises PeerJoined) through its private OnDataChannelOpened/OnDataChannelMessage handlers via
/// reflection, exactly as RtcPeerHost would invoke them from a live DataChannel. This exercises the actual
/// auth gate the events are raised from, not just the pure TryAuthenticateFirstFrame helper (already covered
/// by RemoteCompanionTests).
/// </summary>
public sealed class RtcSessionBridgeAuthEventTests
{
    private static (RtcSessionBridge Bridge, RtcSignalingClient Signaling, RtcPeerHost PeerHost) BuildBridge()
    {
        var settings = new AppSettings();
        var signaling = new RtcSignalingClient("wss://example.invalid", RtcPairing.GenerateCode());
        var peerHost = new RtcPeerHost(signaling, settings);
        var bridge = new RtcSessionBridge(
            peerHost,
            runTurn: _ => Task.FromResult<CompanionManager.RemoteTurnResult?>(null),
            synthesize: _ => Task.FromResult(RemoteAudio.None),
            sttFactory: () => throw new NotSupportedException("not exercised by these tests"),
            audit: (_, _) => Task.CompletedTask,
            settings: settings);
        return (bridge, signaling, peerHost);
    }

    private static void InvokePrivate(object target, string methodName, params object[] args) =>
        typeof(RtcSessionBridge).GetMethod(methodName, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(target, args);

    [Fact]
    public async Task ValidBearer_RaisesPhoneAuthenticated_WithDeviceName()
    {
        var (bridge, signaling, peerHost) = BuildBridge();
        try
        {
            string code = RtcPairing.GenerateCode();
            string token = RtcPairing.DeriveAuthToken(code);
            var device = new PairedDevice("My Phone", RemotePairing.TokenHash(token), DateTime.UtcNow, "rtc");
            // The bridge authenticates against ITS OWN settings' paired-device store (constructor captured it).
            var settingsField = typeof(RtcSessionBridge).GetField("_settings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var settings = (AppSettings)settingsField.GetValue(bridge)!;
            settings.RemotePairedDevices = RemotePairing.AddOrReplaceDevice("[]", device);

            string? authenticatedName = null;
            bool refused = false;
            bridge.PhoneAuthenticated += n => authenticatedName = n;
            bridge.PhoneAuthRefused += () => refused = true;

            InvokePrivate(bridge, "OnDataChannelOpened");
            string authFrame = System.Text.Json.JsonSerializer.Serialize(new { t = "auth", token });
            InvokePrivate(bridge, "OnDataChannelMessage", authFrame);

            Assert.Equal("My Phone", authenticatedName);
            Assert.False(refused);
        }
        finally
        {
            await bridge.DisposeAsync();
            await peerHost.DisposeAsync();
            await signaling.DisposeAsync();
        }
    }

    [Fact]
    public async Task UnknownBearer_RaisesPhoneAuthRefused_NotAuthenticated()
    {
        var (bridge, signaling, peerHost) = BuildBridge();
        try
        {
            string? authenticatedName = null;
            bool refused = false;
            bridge.PhoneAuthenticated += n => authenticatedName = n;
            bridge.PhoneAuthRefused += () => refused = true;

            InvokePrivate(bridge, "OnDataChannelOpened");
            string forgedFrame = System.Text.Json.JsonSerializer.Serialize(new { t = "auth", token = "not-a-real-token" });
            InvokePrivate(bridge, "OnDataChannelMessage", forgedFrame);

            Assert.True(refused);
            Assert.Null(authenticatedName);
        }
        finally
        {
            await bridge.DisposeAsync();
            await peerHost.DisposeAsync();
            await signaling.DisposeAsync();
        }
    }
}
