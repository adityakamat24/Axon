using System.Text;
using System.Text.Json;
using Axon;
using Axon.Core;
using Axon.FastPath;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Workstream F4 — send-to-phone / send-to-PC.
///
/// Covers, at each layer:
///   1. RemoteProtocol: the new phone_item (PC→phone) / phone_share (phone→PC) frame shapes round-trip.
///   2. RemoteSessionService: PushPhoneItem's wire shape; phone_share dispatch, size caps, and the
///      per-DEVICE rate limit (all enforced BEFORE the app-wired PhoneShareReceived callback fires) —
///      the "red" half of red-then-green is proven by disabling each guard in turn and watching the
///      assertion fail (see the guard-defeat notes on each test). The rate limit is keyed by paired-device
///      identity (PhoneShareRateLimiter) and OUTLIVES a single session, so it also survives a reconnect.
///   3. RtcSessionBridge / RemoteServer: PushPhoneItem's honest "not connected" (false) return when no
///      phone session exists on that transport.
///   4. PhoneSendTool: explicit text/url, url sanitization (reuses BoardActionRouter.SanitizeOpenUrl —
///      the SAME gate board route:open uses), the clipboard fallback for "send this to my phone", the
///      not-connected honest reply, and outbound size capping.
///   5. FastPath: "send this to my phone" phrasing routes to send_to_phone with empty args (clipboard
///      resolves 'this'); "send this to my email" does NOT match (negative — precision over recall).
/// </summary>
public sealed class PhoneSendTests
{
    // ── 1. RemoteProtocol frame shapes ──────────────────────────────────────────

    [Fact]
    public void PhoneItem_RoundTrips_TextAndUrlKinds()
    {
        var textMsg = RemoteProtocol.Parse(RemoteProtocol.Serialize(RemoteProtocol.PhoneItem("text", "buy milk")))!;
        Assert.Equal("phone_item", textMsg.T);
        Assert.Equal("text", textMsg.Kind);
        Assert.Equal("buy milk", textMsg.Text);

        var urlMsg = RemoteProtocol.Parse(RemoteProtocol.Serialize(RemoteProtocol.PhoneItem("url", "https://example.com")))!;
        Assert.Equal("url", urlMsg.Kind);
        Assert.Equal("https://example.com", urlMsg.Text);
    }

    [Fact]
    public void PhoneShare_Parses_FromThePhoneWireShape()
    {
        var msg = RemoteProtocol.Parse("""{"t":"phone_share","kind":"url","text":"https://foo.example"}""");
        Assert.NotNull(msg);
        Assert.Equal("phone_share", msg!.T);
        Assert.Equal("url", msg.Kind);
        Assert.Equal("https://foo.example", msg.Text);
    }

    // ── 2. RemoteSessionService: dispatch, caps, rate limit ─────────────────────

    private sealed class ShareHarness : IAsyncDisposable
    {
        public readonly List<string> Sent = new();
        public readonly List<(string Action, string Scope)> Audits = new();
        public readonly List<(string Kind, string Value)> Shares = new();
        public readonly DataChannelWebSocket Ws;
        public readonly RemoteSessionService Session;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _run;

        // Security-review fix: the phone_share rate limit is now keyed by PAIRED-DEVICE IDENTITY in a
        // process-wide static map (PhoneShareRateLimiter), not per-session state — so it survives a
        // reconnect (see PhoneShare_RateLimit_PersistsAcrossReconnect_SameDeviceIdentity below). That means
        // every OTHER test in this class needs its OWN device identity, or they'd all share one rate-limit
        // bucket and flake against each other; a fresh random name per harness (the default) keeps them
        // isolated, while a caller that WANTS to share a window (the reconnect test) passes its own device.
        public ShareHarness(PairedDevice? device = null)
        {
            Ws = new DataChannelWebSocket(t => { lock (Sent) Sent.Add(t); });
            Session = new RemoteSessionService(
                Ws,
                device ?? new PairedDevice("TestPhone-" + Guid.NewGuid().ToString("N")[..8], "hash", DateTime.UtcNow),
                runTurn: _ => Task.FromResult<CompanionManager.RemoteTurnResult?>(null),
                synthesize: _ => Task.FromResult(RemoteAudio.None),
                sttFactory: () => throw new NotSupportedException("not exercised by these tests"),
                audit: (action, scope) => { lock (Audits) Audits.Add((action, scope)); return Task.CompletedTask; });
            Session.PhoneShareReceived = (kind, value) => { lock (Shares) Shares.Add((kind, value)); };
            _run = Session.RunAsync(_cts.Token);
        }

        public List<string> Snapshot() { lock (Sent) return new List<string>(Sent); }
        public List<(string, string)> ShareSnapshot() { lock (Shares) return new List<(string, string)>(Shares); }

        public async Task<bool> Eventually(Func<bool> probe, int ms = 3000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < deadline)
            {
                if (probe()) return true;
                await Task.Delay(10);
            }
            return probe();
        }

        public async ValueTask DisposeAsync()
        {
            Ws.MarkClosed();
            _cts.Cancel();
            try { await Task.WhenAny(_run, Task.Delay(2000)); } catch { }
            _cts.Dispose();
        }
    }

    [Fact]
    public async Task PushPhoneItem_SendsWellFormedPhoneItemFrame()
    {
        await using var h = new ShareHarness();
        h.Session.PushPhoneItem("url", "https://example.com/a");
        Assert.True(await h.Eventually(() => h.Snapshot().Any(f => f.Contains("\"phone_item\""))));

        string frame = h.Snapshot().First(f => f.Contains("\"phone_item\""));
        var msg = RemoteProtocol.Parse(frame);
        Assert.Equal("phone_item", msg!.T);
        Assert.Equal("url", msg.Kind);
        Assert.Equal("https://example.com/a", msg.Text);
    }

    [Fact]
    public async Task PhoneShare_Text_DispatchesToCallback()
    {
        await using var h = new ShareHarness();
        h.Ws.Inject("""{"t":"phone_share","kind":"text","text":"grab milk"}""");
        Assert.True(await h.Eventually(() => h.ShareSnapshot().Count == 1));
        Assert.Equal(("text", "grab milk"), h.ShareSnapshot()[0]);
    }

    [Fact]
    public async Task PhoneShare_Url_DispatchesToCallback()
    {
        await using var h = new ShareHarness();
        h.Ws.Inject("""{"t":"phone_share","kind":"url","text":"https://example.com/x"}""");
        Assert.True(await h.Eventually(() => h.ShareSnapshot().Count == 1));
        Assert.Equal(("url", "https://example.com/x"), h.ShareSnapshot()[0]);
    }

    [Fact]
    public async Task PhoneShare_UnknownKind_IsDroppedSilently()
    {
        // GUARD-DEFEAT PROOF: removing the kind allowlist check in HandlePhoneShare would let this
        // through — the ping below proves the session keeps running (no crash) while the share is dropped.
        await using var h = new ShareHarness();
        h.Ws.Inject("""{"t":"phone_share","kind":"email","text":"hello"}""");
        h.Ws.Inject("""{"t":"ping"}""");
        Assert.True(await h.Eventually(() => h.Snapshot().Any(f => f.Contains("\"pong\""))));
        Assert.Empty(h.ShareSnapshot());
    }

    [Fact]
    public async Task PhoneShare_OversizedText_IsDropped_AndAudited()
    {
        await using var h = new ShareHarness();
        string huge = new string('a', PhoneShareLimits.MaxTextBytes + 1);
        h.Ws.Inject(JsonSerializer.Serialize(new { t = "phone_share", kind = "text", text = huge }));
        Assert.True(await h.Eventually(() => h.Audits.Any(a => a.Action == "remote.phone_share.oversize_drop")));
        Assert.Empty(h.ShareSnapshot()); // never reached the callback
    }

    [Fact]
    public async Task PhoneShare_OversizedUrl_IsDropped_AndAudited()
    {
        await using var h = new ShareHarness();
        string hugeUrl = "https://example.com/" + new string('a', PhoneShareLimits.MaxUrlBytes);
        h.Ws.Inject(JsonSerializer.Serialize(new { t = "phone_share", kind = "url", text = hugeUrl }));
        Assert.True(await h.Eventually(() => h.Audits.Any(a => a.Action == "remote.phone_share.oversize_drop")));
        Assert.Empty(h.ShareSnapshot());
    }

    [Fact]
    public async Task PhoneShare_WithinCap_IsAccepted()
    {
        // The boundary case, complementing the oversize test above — proves the cap is "> max", not "off by one".
        await using var h = new ShareHarness();
        string exact = new string('a', PhoneShareLimits.MaxTextBytes);
        h.Ws.Inject(JsonSerializer.Serialize(new { t = "phone_share", kind = "text", text = exact }));
        Assert.True(await h.Eventually(() => h.ShareSnapshot().Count == 1));
    }

    [Fact]
    public async Task PhoneShare_RateLimit_AllowsTenThenDropsTheEleventh()
    {
        await using var h = new ShareHarness();
        for (int i = 0; i < PhoneShareLimits.MaxSharesPerMinute; i++)
            h.Ws.Inject(JsonSerializer.Serialize(new { t = "phone_share", kind = "text", text = $"item {i}" }));
        Assert.True(await h.Eventually(() => h.ShareSnapshot().Count == PhoneShareLimits.MaxSharesPerMinute));

        // The 11th within the same rolling minute must be dropped, not silently queued.
        h.Ws.Inject(JsonSerializer.Serialize(new { t = "phone_share", kind = "text", text = "one too many" }));
        Assert.True(await h.Eventually(() => h.Audits.Any(a => a.Action == "remote.phone_share.rate_limited")));
        Assert.Equal(PhoneShareLimits.MaxSharesPerMinute, h.ShareSnapshot().Count); // still 10 — the 11th never arrived
    }

    [Fact]
    public async Task PhoneShare_RateLimit_PersistsAcrossReconnect_SameDeviceIdentity()
    {
        // GUARD-DEFEAT PROOF: before this fix, the rate limit lived in RemoteSessionService's own instance
        // state (_shareTimestamps) — a brand-new RemoteSessionService for the SAME device (exactly what a
        // dropped+reopened connection produces) started with an empty queue, so the phone could reset its
        // budget just by reconnecting. Keying the window by device identity in a process-wide map fixes
        // that: the second harness below is a genuinely fresh session/socket/service, yet its first share
        // must still be rejected because the window belongs to the DEVICE, not the session.
        var device = new PairedDevice(
            "ReconnectPhone", "hash", DateTime.UtcNow, "device-reconnect-" + Guid.NewGuid().ToString("N"));

        await using (var first = new ShareHarness(device))
        {
            for (int i = 0; i < PhoneShareLimits.MaxSharesPerMinute; i++)
                first.Ws.Inject(JsonSerializer.Serialize(new { t = "phone_share", kind = "text", text = $"item {i}" }));
            Assert.True(await first.Eventually(() => first.ShareSnapshot().Count == PhoneShareLimits.MaxSharesPerMinute));
        } // the phone drops the connection here — RunAsync exits, RemoteSessionService instance goes away

        // Reconnect: a wholly new socket + RemoteSessionService instance for the SAME paired-device identity.
        await using var second = new ShareHarness(device);
        second.Ws.Inject(JsonSerializer.Serialize(new { t = "phone_share", kind = "text", text = "one too many" }));
        Assert.True(await second.Eventually(() => second.Audits.Any(a => a.Action == "remote.phone_share.rate_limited")));
        Assert.Empty(second.ShareSnapshot()); // the reconnect did NOT reset the budget
    }

    // ── 3. Transport-level "no phone connected" honesty ─────────────────────────

    [Fact]
    public async Task RtcSessionBridge_PushPhoneItem_ReturnsFalse_WhenNoSessionIsAuthenticated()
    {
        var settings = new AppSettings();
        var signaling = new RtcSignalingClient("wss://example.invalid", RtcPairing.GenerateCode());
        var peerHost = new RtcPeerHost(signaling, settings);
        var bridge = new RtcSessionBridge(
            peerHost,
            runTurn: _ => Task.FromResult<CompanionManager.RemoteTurnResult?>(null),
            synthesize: _ => Task.FromResult(RemoteAudio.None),
            sttFactory: () => throw new NotSupportedException("not exercised by this test"),
            audit: (_, _) => Task.CompletedTask,
            settings: settings);
        try
        {
            // No DataChannel ever opened — no session exists — the honest answer is false, never a silent queue.
            Assert.False(bridge.PushPhoneItem("text", "hello"));
        }
        finally
        {
            await bridge.DisposeAsync();
            await peerHost.DisposeAsync();
            await signaling.DisposeAsync();
        }
    }

    [Fact]
    public async Task RemoteServer_PushPhoneItem_ReturnsFalse_WhenNoActiveSession()
    {
        var settings = new AppSettings { RemotePort = 34599 };
        await using var server = new RemoteServer(
            settings,
            runTurn: _ => Task.FromResult<CompanionManager.RemoteTurnResult?>(null),
            synthesize: _ => Task.FromResult(RemoteAudio.None),
            sttFactory: () => throw new NotSupportedException("not exercised by this test"),
            audit: (_, _) => Task.CompletedTask,
            persist: () => { });

        // Server is never Started — no LAN session exists — must report honestly, not throw or silently queue.
        Assert.False(server.PushPhoneItem("text", "hello"));
    }

    // ── 4. PhoneSendTool ─────────────────────────────────────────────────────────

    private sealed class FakeSender
    {
        public readonly List<(string Kind, string Value)> Sent = new();
        public bool Connected = true;
        public bool Send(string kind, string value)
        {
            if (!Connected) return false;
            Sent.Add((kind, value));
            return true;
        }
    }

    private static JsonElement Input(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public async Task ExecuteAsync_ExplicitText_SendsAsTextKind()
    {
        var sender = new FakeSender();
        var tool = new PhoneSendTool(sender.Send, new PerceptionReads());

        ToolResult r = await tool.ExecuteAsync("t1", Input(new { text = "grab milk" }));

        Assert.False(r.IsError);
        Assert.Single(sender.Sent);
        Assert.Equal(("text", "grab milk"), sender.Sent[0]);
        Assert.Contains("phone", r.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_ExplicitValidUrl_SendsAsUrlKind_Sanitized()
    {
        var sender = new FakeSender();
        var tool = new PhoneSendTool(sender.Send, new PerceptionReads());

        ToolResult r = await tool.ExecuteAsync("t2", Input(new { url = "https://example.com/path?q=1" }));

        Assert.False(r.IsError);
        Assert.Single(sender.Sent);
        Assert.Equal("url", sender.Sent[0].Kind);
        Assert.Equal("https://example.com/path?q=1", sender.Sent[0].Value);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/secrets.txt")]
    [InlineData("not a url")]
    public async Task ExecuteAsync_InvalidUrl_Errors_AndNeverSends(string badUrl)
    {
        // GUARD-DEFEAT PROOF: this is the exact same gate board route:open uses (SanitizeOpenUrl) — bypassing
        // it here would let a javascript:/file: scheme reach the phone shell's "open" affordance.
        var sender = new FakeSender();
        var tool = new PhoneSendTool(sender.Send, new PerceptionReads());

        ToolResult r = await tool.ExecuteAsync("t3", Input(new { url = badUrl }));

        Assert.True(r.IsError);
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task ExecuteAsync_PhoneNotConnected_ReturnsHonestNonErrorReply()
    {
        var sender = new FakeSender { Connected = false };
        var tool = new PhoneSendTool(sender.Send, new PerceptionReads());

        ToolResult r = await tool.ExecuteAsync("t4", Input(new { text = "hi" }));

        Assert.False(r.IsError); // not a failure — an honest status
        Assert.Contains("isn't connected", r.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_OutboundTextOverCap_IsTruncated()
    {
        var sender = new FakeSender();
        var tool = new PhoneSendTool(sender.Send, new PerceptionReads());
        string huge = new string('q', PhoneShareLimits.MaxTextBytes + 5000);

        ToolResult r = await tool.ExecuteAsync("t5", Input(new { text = huge }));

        Assert.False(r.IsError);
        Assert.Single(sender.Sent);
        Assert.True(Encoding.UTF8.GetByteCount(sender.Sent[0].Value) <= PhoneShareLimits.MaxTextBytes);
    }

    [Fact]
    public async Task ExecuteAsync_NoArgs_FallsBackToClipboard_BestEffort()
    {
        // Best-effort like ReadClipboard_RunsWithoutThrowing_AndIsMarkedUntrusted (PerceptionToolTests): a
        // headless/locked CI desktop can fail to set the clipboard, so this only asserts the round-trip
        // when the STA set actually succeeded — it always asserts "no throw" either way.
        string sentinel = "axon-phone-send-" + Guid.NewGuid().ToString("N");
        bool clipboardSet = TrySetClipboardTextSta(sentinel);

        var sender = new FakeSender();
        var tool = new PhoneSendTool(sender.Send, new PerceptionReads());
        ToolResult r = await tool.ExecuteAsync("t6", Input(new { }));
        _ = r; // exercised for "must not throw"; only asserted below when the clipboard write is verified

        if (clipboardSet)
        {
            Assert.False(r.IsError);
            Assert.Single(sender.Sent);
            Assert.Equal("text", sender.Sent[0].Kind);
            Assert.Equal(sentinel, sender.Sent[0].Value);
        }
    }

    [Fact]
    public async Task ExecuteAsync_NoArgs_EmptyClipboard_ErrorsHonestly()
    {
        TrySetClipboardTextSta(""); // best-effort clear

        var sender = new FakeSender();
        var reads = new PerceptionReads();
        var tool = new PhoneSendTool(sender.Send, reads);
        ToolResult r = await tool.ExecuteAsync("t7", Input(new { }));

        // Only assert when we could actually verify the clipboard is empty (best-effort, same posture as
        // the existing read_clipboard test) — a headless/locked CI desktop may not let us clear it.
        if (string.IsNullOrWhiteSpace(reads.ReadClipboard()))
        {
            Assert.True(r.IsError);
            Assert.Contains("nothing to send", r.Content, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(sender.Sent);
        }
    }

    private static bool TrySetClipboardTextSta(string value)
    {
        bool ok = false;
        var t = new Thread(() =>
        {
            try
            {
                if (value.Length == 0) System.Windows.Forms.Clipboard.Clear();
                else System.Windows.Forms.Clipboard.SetText(value);
                ok = true;
            }
            catch { ok = false; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        if (!t.Join(TimeSpan.FromSeconds(5)))
            return false;
        return ok;
    }

    // ── 5. FastPath: "send this to my phone" ─────────────────────────────────────

    [Theory]
    [InlineData("send this to my phone")]
    [InlineData("send that to my phone")]
    [InlineData("share this with my phone")]
    [InlineData("copy this to my phone")]
    public void FastPath_SendThisToMyPhone_RoutesToSendToPhone_WithEmptyArgs(string utterance)
    {
        var router = new FastIntentRouter(SystemClock.Instance, null);
        var r = router.TryRoute(utterance, new FastPathContext());

        Assert.NotNull(r);
        Assert.Equal("send_to_phone", r!.ToolName);
        Assert.Equal(JsonValueKind.Object, r.ArgsJson.ValueKind);
        Assert.False(r.ArgsJson.EnumerateObject().Any()); // empty — the tool resolves 'this' from the clipboard
        Assert.Equal(ReplyStrategy.UseToolResult, r.ReplyStrategy);
    }

    [Fact]
    public void FastPath_Allowlist_IncludesSendToPhone()
    {
        Assert.True(FastPathAllowlist.IsAllowed("send_to_phone"));
    }

    [Theory]
    [InlineData("send this to my email")]
    [InlineData("send this to Sam")]
    [InlineData("send this document to my phone number")]
    public void FastPath_DoesNotMatch_NonPhoneTargets(string utterance)
    {
        var router = new FastIntentRouter(SystemClock.Instance, null);
        var r = router.TryRoute(utterance, new FastPathContext());
        Assert.Null(r);
    }
}
