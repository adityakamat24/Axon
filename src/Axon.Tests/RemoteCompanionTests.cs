using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the phone companion's PURE pieces (<see cref="RemotePairing"/> crypto/bookkeeping,
/// <see cref="RemoteProtocol"/> wire contract, the PWA's critical markers) and the Kestrel server's
/// security-relevant endpoints (offline, loopback, no Save() side effects — only rejection paths).
/// </summary>
public sealed class RemoteCompanionTests
{
    // ── RemotePairing (pure) ──

    [Fact]
    public void Pairing_TokenMintHashVerify_RoundTrips_AndRejectsWrongTokens()
    {
        string token = RemotePairing.MintToken();
        Assert.True(token.Length >= 40);                    // 256 bits base64url
        Assert.DoesNotContain('+', token);                  // url-safe
        string hash = RemotePairing.TokenHash(token);

        Assert.True(RemotePairing.Verify(token, hash));
        Assert.False(RemotePairing.Verify(RemotePairing.MintToken(), hash));
        Assert.False(RemotePairing.Verify("", hash));
        Assert.False(RemotePairing.Verify(token, ""));
    }

    [Fact]
    public void Pairing_Authenticate_FindsTheRightDevice_AmongMany()
    {
        string t1 = RemotePairing.MintToken(), t2 = RemotePairing.MintToken();
        var devices = new[]
        {
            new PairedDevice("Pixel", RemotePairing.TokenHash(t1), DateTime.UtcNow),
            new PairedDevice("iPad", RemotePairing.TokenHash(t2), DateTime.UtcNow),
        };
        Assert.Equal("iPad", RemotePairing.Authenticate(t2, devices)?.Name);
        Assert.Null(RemotePairing.Authenticate(RemotePairing.MintToken(), devices));
    }

    [Fact]
    public void Pairing_Codes_AreUnambiguous_TtlBound_AndConstantTimeMatched()
    {
        string code = RemotePairing.MintPairingCode();
        Assert.Equal(6, code.Length);
        Assert.DoesNotContain('0', code); // no 0/O/1/I ambiguity
        Assert.DoesNotContain('O', code);

        Assert.True(RemotePairing.CodeMatches(code.ToLowerInvariant(), code)); // case-insensitive
        Assert.False(RemotePairing.CodeMatches("XXXXXX", code));
        Assert.False(RemotePairing.CodeMatches("", code));

        var minted = DateTime.UtcNow;
        Assert.True(RemotePairing.CodeStillValid(minted, minted.AddMinutes(4)));   // inside the 5-min TTL
        Assert.False(RemotePairing.CodeStillValid(minted, minted.AddMinutes(6)));  // past it
        Assert.False(RemotePairing.CodeStillValid(minted, minted.AddMinutes(-1))); // clock skew = invalid
    }

    [Fact]
    public void Pairing_DeviceList_AddRemove_RoundTrips_AndSurvivesGarbage()
    {
        string json = RemotePairing.AddDevice(null, new PairedDevice("Pixel", "hashA", DateTime.UtcNow));
        json = RemotePairing.AddDevice(json, new PairedDevice("iPad", "hashB", DateTime.UtcNow));
        Assert.Equal(2, RemotePairing.DeserializeDevices(json).Count);

        json = RemotePairing.RemoveDevice(json, "hashA");
        var left = RemotePairing.DeserializeDevices(json);
        Assert.Single(left);
        Assert.Equal("iPad", left[0].Name);

        Assert.Empty(RemotePairing.DeserializeDevices("not json"));
        Assert.Empty(RemotePairing.DeserializeDevices(null));
    }

    [Fact]
    public void Pairing_AddOrReplace_DedupesByDeviceId_AndCollapsesLegacyByName()
    {
        // Re-pairing the SAME phone (same DeviceId) replaces its entry — no duplicate pile-up (the reported bug).
        string json = RemotePairing.AddOrReplaceDevice(null, new PairedDevice("Pixel", "h1", DateTime.UtcNow, "dev-A"));
        json = RemotePairing.AddOrReplaceDevice(json, new PairedDevice("Pixel", "h2", DateTime.UtcNow, "dev-A"));
        var devices = RemotePairing.DeserializeDevices(json);
        Assert.Single(devices);
        Assert.Equal("h2", devices[0].TokenHash); // the latest token won

        // A DIFFERENT phone (different id) is kept separately.
        json = RemotePairing.AddOrReplaceDevice(json, new PairedDevice("iPad", "h3", DateTime.UtcNow, "dev-B"));
        Assert.Equal(2, RemotePairing.DeserializeDevices(json).Count);

        // Legacy entries with no DeviceId collapse by Name (cleans up the pile made before stable ids existed).
        string legacy = RemotePairing.AddDevice(null, new PairedDevice("Phone", "old1", DateTime.UtcNow));
        legacy = RemotePairing.AddDevice(legacy, new PairedDevice("Phone", "old2", DateTime.UtcNow));
        Assert.Equal(2, RemotePairing.DeserializeDevices(legacy).Count); // the duplicate state
        legacy = RemotePairing.AddOrReplaceDevice(legacy, new PairedDevice("Phone", "new", DateTime.UtcNow));
        var cleaned = RemotePairing.DeserializeDevices(legacy);
        Assert.Single(cleaned);
        Assert.Equal("new", cleaned[0].TokenHash);
    }

    // ── RTC app-layer device auth (RtcSessionBridge.TryAuthenticateFirstFrame — fail closed) ──

    [Fact]
    public void Rtc_FirstFrameAuth_ValidBearer_AuthenticatesAgainstStore()
    {
        // The phone presents the code-derived auth token as its first DataChannel frame; the registered RTC
        // device's TokenHash is the hash of that derived token (RemoteServer.RegisterRtcDevice). A matching
        // bearer must authenticate — this is what opens a VALID session (text + voice then ride normally).
        string code = RtcPairing.GenerateCode();
        string bearer = RtcPairing.DeriveAuthToken(code);
        string store = RemotePairing.SerializeDevices(new[]
        {
            new PairedDevice("Phone (Remote)", RemotePairing.TokenHash(bearer), DateTime.UtcNow, "rtc"),
        });

        string frame = RemoteProtocol.Serialize(new RemoteProtocol.Msg("auth", Token: bearer));
        PairedDevice? device = RtcSessionBridge.TryAuthenticateFirstFrame(frame, store);
        Assert.NotNull(device);
        Assert.Equal("Phone (Remote)", device!.Name);
    }

    [Fact]
    public void Rtc_FirstFrameAuth_UnknownBearer_IsRefused_NoSyntheticDevice()
    {
        // A bearer derived from a DIFFERENT code (i.e. not the registered one) must NOT authenticate. The old
        // code fabricated a synthetic device on miss — that fallback is gone; an unknown bearer fails closed.
        string registeredCode = RtcPairing.GenerateCode();
        string registeredBearer = RtcPairing.DeriveAuthToken(registeredCode);
        string store = RemotePairing.SerializeDevices(new[]
        {
            new PairedDevice("Phone (Remote)", RemotePairing.TokenHash(registeredBearer), DateTime.UtcNow, "rtc"),
        });

        string attackerBearer = RtcPairing.DeriveAuthToken(RtcPairing.GenerateCode()); // a different code
        string frame = RemoteProtocol.Serialize(new RemoteProtocol.Msg("auth", Token: attackerBearer));
        Assert.Null(RtcSessionBridge.TryAuthenticateFirstFrame(frame, store));
    }

    [Fact]
    public void Rtc_FirstFrameAuth_AbsentOrMalformed_IsRefused()
    {
        string bearer = RtcPairing.DeriveAuthToken(RtcPairing.GenerateCode());
        string store = RemotePairing.SerializeDevices(new[]
        {
            new PairedDevice("Phone (Remote)", RemotePairing.TokenHash(bearer), DateTime.UtcNow, "rtc"),
        });

        // No token field at all.
        Assert.Null(RtcSessionBridge.TryAuthenticateFirstFrame(
            RemoteProtocol.Serialize(new RemoteProtocol.Msg("auth")), store));
        // Wrong discriminator (a turn frame can't authenticate, even if it somehow carried a token).
        Assert.Null(RtcSessionBridge.TryAuthenticateFirstFrame(
            RemoteProtocol.Serialize(new RemoteProtocol.Msg("text", Text: "hi", Token: bearer)), store));
        // Garbage / empty frames.
        Assert.Null(RtcSessionBridge.TryAuthenticateFirstFrame("", store));
        Assert.Null(RtcSessionBridge.TryAuthenticateFirstFrame("not json", store));
        Assert.Null(RtcSessionBridge.TryAuthenticateFirstFrame(
            RemoteProtocol.Serialize(new RemoteProtocol.Msg("auth", Token: bearer)), null)); // empty store
    }

    [Fact]
    public void Rtc_FirstFrameAuth_RevokedDevice_IsRefused()
    {
        // Pairing registers the RTC device; "Unpair device" removes it. A revoked device's bearer must then fail
        // closed — this is the revocation the synthetic-device fallback used to bypass.
        string code = RtcPairing.GenerateCode();
        string bearer = RtcPairing.DeriveAuthToken(code);
        string tokenHash = RemotePairing.TokenHash(bearer);

        string store = RemotePairing.SerializeDevices(new[]
        {
            new PairedDevice("Phone (Remote)", tokenHash, DateTime.UtcNow, "rtc"),
        });
        // Sanity: paired → authenticates.
        Assert.NotNull(RtcSessionBridge.TryAuthenticateFirstFrame(
            RemoteProtocol.Serialize(new RemoteProtocol.Msg("auth", Token: bearer)), store));

        // Revoke (RemoveDevice by tokenHash, mirroring RemoteServer.RevokeDevice) → the same bearer is refused.
        string afterRevoke = RemotePairing.RemoveDevice(store, tokenHash);
        Assert.Null(RtcSessionBridge.TryAuthenticateFirstFrame(
            RemoteProtocol.Serialize(new RemoteProtocol.Msg("auth", Token: bearer)), afterRevoke));
    }

    [Fact]
    public void Rtc_RegisterRtcDevice_IsRevocable_AndIdempotent()
    {
        // RemoteServer.RegisterRtcDevice writes the code-derived bearer hash into the device store under the
        // stable RTC id, so re-registering the same code REPLACES (never piles up) and the entry is revocable.
        var settings = new AppSettings { RemotePort = FreePort() };
        var server = new RemoteServer(
            settings,
            runTurn: _ => Task.FromResult<CompanionManager.RemoteTurnResult?>(null),
            synthesize: _ => Task.FromResult(RemoteAudio.None),
            sttFactory: () => throw new InvalidOperationException(),
            audit: (_, _) => Task.CompletedTask,
            persist: () => { });

        string code = RtcPairing.GenerateCode();
        server.RegisterRtcDevice(code);
        server.RegisterRtcDevice(code); // idempotent — same stable id replaces
        var devices = RemotePairing.DeserializeDevices(settings.RemotePairedDevices);
        Assert.Single(devices);

        // The registered hash matches the derived bearer (so the phone authenticates), and revoke removes it.
        string bearer = RtcPairing.DeriveAuthToken(code);
        Assert.Equal(RemotePairing.TokenHash(bearer), devices[0].TokenHash);
        server.RevokeDevice(devices[0].TokenHash, devices[0].Name);
        Assert.Empty(RemotePairing.DeserializeDevices(settings.RemotePairedDevices));
    }

    // ── RemoteProtocol (pure) ──

    [Fact]
    public void Protocol_AllPcToPhoneShapes_RoundTrip()
    {
        Assert.Equal("idle", RemoteProtocol.Parse(RemoteProtocol.Serialize(RemoteProtocol.State("idle")))!.S);
        Assert.Equal("hey", RemoteProtocol.Parse(RemoteProtocol.Serialize(RemoteProtocol.Reply("hey")))!.Text);
        var board = RemoteProtocol.Parse(RemoteProtocol.Serialize(RemoteProtocol.Board("News", "<html>x</html>")))!;
        Assert.Equal("News", board.Title);
        Assert.Contains("<html>", board.Html);
        var audio = RemoteProtocol.Parse(RemoteProtocol.Serialize(RemoteProtocol.Audio(new byte[] { 1, 2, 3 })))!;
        Assert.Equal(new byte[] { 1, 2, 3 }, Convert.FromBase64String(audio.B64!));
        var confirm = RemoteProtocol.Parse(RemoteProtocol.Serialize(
            RemoteProtocol.ConfirmReq("abc", "Delete?", "file x", "delete_file", "{path}")))!;
        Assert.Equal("abc", confirm.Id);
        Assert.Equal("delete_file", confirm.Tool);
    }

    [Fact]
    public void Protocol_Audio_CarriesMime_AndDefaultsToMpeg()
    {
        // Default (ElevenLabs MP3) — back-compat with the original single-arg call.
        var mp3 = RemoteProtocol.Parse(RemoteProtocol.Serialize(RemoteProtocol.Audio(new byte[] { 1, 2, 3 })))!;
        Assert.Equal("audio/mpeg", mp3.Mime);
        Assert.Equal(new byte[] { 1, 2, 3 }, Convert.FromBase64String(mp3.B64!));

        // Local voice WAV — the phone needs the mime to pick the right data URL.
        var wav = RemoteProtocol.Parse(RemoteProtocol.Serialize(RemoteProtocol.Audio(new byte[] { 4, 5 }, "audio/wav")))!;
        Assert.Equal("audio/wav", wav.Mime);
        Assert.Equal(new byte[] { 4, 5 }, Convert.FromBase64String(wav.B64!));
    }

    [Fact]
    public void Protocol_Activity_RoundTrips()
    {
        var a = RemoteProtocol.Parse(RemoteProtocol.Serialize(RemoteProtocol.Activity("Searching the web")))!;
        Assert.Equal("activity", a.T);
        Assert.Equal("Searching the web", a.Text);
    }

    [Fact]
    public void Protocol_PhoneToPc_Parses_AndHostileInputIsNull()
    {
        var text = RemoteProtocol.Parse("""{"t":"text","text":"hello"}""");
        Assert.Equal("hello", text!.Text);
        var conf = RemoteProtocol.Parse("""{"t":"confirm","id":"x1","approved":true}""");
        Assert.True(conf!.Approved);

        Assert.Null(RemoteProtocol.Parse(""));
        Assert.Null(RemoteProtocol.Parse("not json"));
        Assert.Null(RemoteProtocol.Parse("{}"));            // no discriminator
        Assert.Null(RemoteProtocol.Parse("[1,2,3]"));
    }

    // ── PhonePage (the PWA's load-bearing markers) ──

    [Fact]
    public void PhonePage_CarriesTheLoadBearingPieces()
    {
        string html = PhonePage.Html;
        Assert.Contains("isSecureContext", html);          // mic gated on secure context, by design
        Assert.Contains("AudioWorkletProcessor", html);    // raw-PCM capture path
        Assert.Contains("toPcm16k", html);                 // the 16k resample port
        Assert.Contains("/api/pair", html);                // pairing flow
        Assert.Contains("/api/session?token=", html);      // authenticated WS
        Assert.Contains("confirm_req", html);              // phone confirmation card
        Assert.Contains("pointerdown", html);              // hold-to-talk
        Assert.Contains("axonToken", html);                // token persistence
        Assert.Contains("\"display\": \"standalone\"", PhonePage.Manifest);
        // Local-first phone UX wins:
        Assert.Contains("playAudio", html);                // plays whatever mime (WAV local / MP3 ElevenLabs)
        Assert.Contains("data:' + (mime", html);           // mime-driven data URL (not hard-coded audio/mpeg)
        Assert.Contains("setActivity", html);              // glass-box activity line during a turn
        Assert.Contains("stopReplyAudio", html);           // tap-to-stop the spoken reply
        Assert.Contains("Back online", html);              // reconnect banner
    }

    // ── RemoteServer (offline integration: rejection paths only — never touches real settings.Save) ──

    [Fact]
    public async Task Server_ServesPage_RejectsUnpairedEverything()
    {
        int port = FreePort();
        var settings = new AppSettings { RemotePort = port };
        await using var server = new RemoteServer(
            settings,
            runTurn: _ => Task.FromResult<CompanionManager.RemoteTurnResult?>(null),
            synthesize: _ => Task.FromResult(RemoteAudio.None),
            sttFactory: () => throw new InvalidOperationException("no voice in this test"),
            audit: (_, _) => Task.CompletedTask,
            persist: () => { });
        server.Start();

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        // The page + manifest serve to anyone (they contain no secrets).
        await Eventually(async () => (await http.GetAsync("/")).IsSuccessStatusCode);
        string page = await http.GetStringAsync("/");
        Assert.Contains("Axon", page);
        Assert.True((await http.GetAsync("/manifest.json")).IsSuccessStatusCode);

        // Pairing without an armed session (no window open) is FORBIDDEN.
        var pair = await http.PostAsync("/api/pair",
            new StringContent("""{"code":"ABCDEF","deviceName":"x"}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, pair.StatusCode);

        // A WS without a valid token is refused (401 surfaces as a failed websocket handshake).
        using var ws = new System.Net.WebSockets.ClientWebSocket();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/api/session?token=garbage"), CancellationToken.None));
    }

    [Fact]
    public async Task Server_PairingCode_IsWindowScopedAndSingleUse_ViaBeginEnd()
    {
        int port = FreePort();
        var settings = new AppSettings { RemotePort = port };
        await using var server = new RemoteServer(
            settings,
            runTurn: _ => Task.FromResult<CompanionManager.RemoteTurnResult?>(null),
            synthesize: _ => Task.FromResult(RemoteAudio.None),
            sttFactory: () => throw new InvalidOperationException(),
            audit: (_, _) => Task.CompletedTask,
            persist: () => { });
        server.Start();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await Eventually(async () => (await http.GetAsync("/")).IsSuccessStatusCode);

        string code = server.BeginPairing();
        server.EndPairing(); // window closed — the code must die with it
        var pair = await http.PostAsync("/api/pair",
            new StringContent($$"""{"code":"{{code}}","deviceName":"x"}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, pair.StatusCode);
    }

    [Fact]
    public async Task Server_ServesVapidKey_AndServiceWorker()
    {
        int port = FreePort();
        var settings = new AppSettings { RemotePort = port };
        await using var server = new RemoteServer(
            settings,
            runTurn: _ => Task.FromResult<CompanionManager.RemoteTurnResult?>(null),
            synthesize: _ => Task.FromResult(RemoteAudio.None),
            sttFactory: () => throw new InvalidOperationException(),
            audit: (_, _) => Task.CompletedTask,
            persist: () => { });
        server.GetVapidPublicKey = () => "BTestPublicKey";
        server.Start();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await Eventually(async () => (await http.GetAsync("/")).IsSuccessStatusCode);

        var vapid = await http.GetStringAsync("/api/vapid");
        Assert.Contains("BTestPublicKey", vapid);

        // The CA download endpoint serves the cert for the phone to trust (right content-type).
        server.CaCer = () => new byte[] { 1, 2, 3, 4 };
        var caRes = await http.GetAsync("/ca.cer");
        Assert.True(caRes.IsSuccessStatusCode);
        Assert.Equal("application/x-x509-ca-cert", caRes.Content.Headers.ContentType!.MediaType);

        var sw = await http.GetAsync("/sw.js");
        Assert.True(sw.IsSuccessStatusCode);
        Assert.Contains("javascript", sw.Content.Headers.ContentType!.ToString());
        Assert.Contains("addEventListener('push'", await sw.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Server_Pair_AcceptsCamelCaseBody_AndMintsToken()
    {
        // Regression: the phone sends camelCase ("code"/"deviceName"); a case-sensitive parser read them as
        // empty and rejected every correct code. An armed code with a camelCase body MUST succeed.
        int port = FreePort();
        var settings = new AppSettings { RemotePort = port };
        await using var server = new RemoteServer(
            settings,
            runTurn: _ => Task.FromResult<CompanionManager.RemoteTurnResult?>(null),
            synthesize: _ => Task.FromResult(RemoteAudio.None),
            sttFactory: () => throw new InvalidOperationException(),
            audit: (_, _) => Task.CompletedTask,
            persist: () => { });
        server.Start();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await Eventually(async () => (await http.GetAsync("/")).IsSuccessStatusCode);

        string code = server.BeginPairing();
        var pair = await http.PostAsync("/api/pair",
            new StringContent($$"""{"code":"{{code}}","deviceName":"Pixel"}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(System.Net.HttpStatusCode.OK, pair.StatusCode);
        string json = await pair.Content.ReadAsStringAsync();
        Assert.Contains("token", json);
        // Single-use: the same code is now spent.
        var again = await http.PostAsync("/api/pair",
            new StringContent($$"""{"code":"{{code}}","deviceName":"Pixel"}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, again.StatusCode);
    }

    // ── Web Push: PushSubscriptions (pure) ──

    [Fact]
    public void PushSubscriptions_AddOrReplace_OnePerDevice_RoundTrips_AndRemoves()
    {
        string json = PushSubscriptions.AddOrReplace(null, new PushSubscriptionRecord("dev1", "https://push/a", "p1", "a1"));
        json = PushSubscriptions.AddOrReplace(json, new PushSubscriptionRecord("dev2", "https://push/b", "p2", "a2"));
        Assert.Equal(2, PushSubscriptions.Deserialize(json).Count);

        // Re-subscribe same device → replaces (one per device), keeps the newest endpoint.
        json = PushSubscriptions.AddOrReplace(json, new PushSubscriptionRecord("dev1", "https://push/a2", "p1b", "a1b"));
        var subs = PushSubscriptions.Deserialize(json);
        Assert.Equal(2, subs.Count);
        Assert.Equal("https://push/a2", subs.First(s => s.TokenHash == "dev1").Endpoint);

        // Prune by endpoint (the 410 path) and by device (revoke).
        Assert.Single(PushSubscriptions.Deserialize(PushSubscriptions.RemoveByEndpoint(json, "https://push/a2")));
        Assert.Single(PushSubscriptions.Deserialize(PushSubscriptions.RemoveByTokenHash(json, "dev1")));
        Assert.Empty(PushSubscriptions.Deserialize("garbage"));
    }

    // ── Web Push: PushSender (payload + prune-decision + key gen, no network) ──

    [Fact]
    public void PushSender_BuildPayload_IsDualFormat()
    {
        string p = Axon.PushSender.BuildPayload("Reminder", "stretch", "/");
        Assert.Contains("\"web_push\":8030", p.Replace(" ", ""));   // declarative (iOS 18.4+)
        Assert.Contains("\"notification\"", p);
        Assert.Contains("Reminder", p);
        Assert.Contains("stretch", p);
        Assert.Contains("\"title\"", p);                            // classic fields for the SW fallback
        Assert.Contains("\"url\"", p);
    }

    [Theory]
    [InlineData(404, true)]
    [InlineData(410, true)]
    [InlineData(429, false)]   // rate-limited — keep + retry later
    [InlineData(201, false)]   // accepted
    [InlineData(500, false)]   // transient
    public void PushSender_ShouldPrune_OnlyOnDeadEndpoints(int status, bool prune)
    {
        Assert.Equal(prune, Axon.PushSender.ShouldPrune(status));
    }

    [Fact]
    public void PushSender_EnsureKeys_GeneratesOnce_PersistsStably_AndSendPrunesDeadSubs()
    {
        var settings = new AppSettings();
        bool persisted = false;
        var sender = new Axon.PushSender(settings, (_, _) => Task.CompletedTask, persist: () => persisted = true);

        sender.EnsureKeys();
        Assert.True(persisted);
        Assert.StartsWith("B", settings.VapidPublicKey);            // uncompressed P-256 point, base64url
        Assert.True(settings.VapidPublicKey.Length > 80);
        Assert.False(string.IsNullOrWhiteSpace(settings.VapidPrivateKey));
        string pub = settings.VapidPublicKey;
        sender.EnsureKeys();                                        // idempotent — never rotates
        Assert.Equal(pub, settings.VapidPublicKey);

        // Two stored subs; the fake send marks one dead (410) → it must be pruned, the other kept.
        sender.Store("d1", "https://push/keep", "p", "a");
        sender.Store("d2", "https://push/dead", "p", "a");
        sender.TrySendOverride = (s, _) => Task.FromResult(s.Endpoint.Contains("dead"));
        sender.SendAsync("t", "b").GetAwaiter().GetResult();
        var left = PushSubscriptions.Deserialize(settings.RemotePushSubscriptions);
        Assert.Single(left);
        Assert.Equal("https://push/keep", left[0].Endpoint);
    }

    [Fact]
    public void ServiceWorker_CarriesThePushHandlers()
    {
        string sw = ServiceWorkerJs.Source;
        Assert.Contains("addEventListener('push'", sw);
        Assert.Contains("showNotification", sw);
        Assert.Contains("notificationclick", sw);
        Assert.Contains("pushsubscriptionchange", sw);
    }

    [Fact]
    public void PhonePage_HasNotificationSubscribeFlow()
    {
        string html = PhonePage.Html;
        Assert.Contains("/sw.js", html);
        Assert.Contains("/api/vapid", html);
        Assert.Contains("pushManager.subscribe", html);
        Assert.Contains("push_sub", html);
        Assert.Contains("requestPermission", html);
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task Eventually(Func<Task<bool>> probe)
    {
        for (int i = 0; i < 50; i++)
        {
            try { if (await probe()) return; } catch { }
            await Task.Delay(100);
        }
        Assert.Fail("server did not come up within 5s");
    }
}
