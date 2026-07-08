using System.Net;
using Axon.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Axon;

/// <summary>Reply audio for the phone: the bytes + their media type (WAV for the local voice, MP3 for ElevenLabs).</summary>
public readonly record struct RemoteAudio(byte[] Bytes, string Mime)
{
    public static readonly RemoteAudio None = new(Array.Empty<byte>(), "audio/wav");
}

/// <summary>
/// The phone companion's front door: a Kestrel server hosted INSIDE the WPF process (binds LAN ports with no
/// admin/urlacl, unlike http.sys). OFF by default; started when the owner enables the companion. Serves the
/// single-file PWA, the pairing endpoint (active ONLY while the pairing window is open — opening it IS the
/// consent), and the authenticated WebSocket session. §12: bearer tokens verified constant-time against
/// DPAPI-stored hashes; pair/revoke audited; the turn pipeline itself is unchanged (same gates, same audit).
/// </summary>
public sealed class RemoteServer : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly Func<string, Task<CompanionManager.RemoteTurnResult?>> _runTurn; // Dispatcher-marshalled by App
    private readonly Func<string, Task<RemoteAudio>> _synthesize; // local WAV or ElevenLabs MP3 + its mime
    private readonly Func<Axon.Core.ISttProvider> _sttFactory;
    private readonly Func<string, string, Task> _audit; // (action, scope)
    private readonly Action _persist;                   // persists settings (real Save in App; no-op in tests)
    private WebApplication? _app;

    // Pairing session: exists only while PairPhoneWindow is open; single-use.
    private readonly object _pairGate = new();
    private (string Code, DateTime MintedUtc)? _pairing;

    // The active WS session (single-phone v1 semantics for confirmation routing).
    private volatile RemoteSessionService? _activeSession;

    public RemoteServer(
        AppSettings settings,
        Func<string, Task<CompanionManager.RemoteTurnResult?>> runTurn,
        Func<string, Task<RemoteAudio>> synthesize,
        Func<Axon.Core.ISttProvider> sttFactory,
        Func<string, string, Task> audit,
        Action? persist = null)
    {
        _settings = settings;
        _runTurn = runTurn;
        _synthesize = synthesize;
        _sttFactory = sttFactory;
        _audit = audit;
        _persist = persist ?? (() => settings.Save());
    }

    public bool IsRunning => _app is not null;
    public int Port => _settings.RemotePort;

    /// <summary>The self-signed leaf cert for LAN HTTPS (set by App before Start); null ⇒ HTTP-only.</summary>
    public System.Security.Cryptography.X509Certificates.X509Certificate2? HttpsCert { get; set; }

    /// <summary>The CA the phone installs to trust HTTPS — DER bytes + the one-tap .mobileconfig (set by App).</summary>
    public Func<byte[]>? CaCer { get; set; }
    public Func<string>? CaMobileConfig { get; set; }

    /// <summary>Supplies the VAPID public key for the PWA's subscribe() call (App wires this to PushSender).</summary>
    public Func<string>? GetVapidPublicKey { get; set; }

    /// <summary>Stores a phone's push subscription (App wires this to PushSender.Store): (tokenHash, endpoint, p256dh, auth).</summary>
    public Action<string, string, string, string>? StoreSubscription { get; set; }

    /// <summary>Fired when a device is revoked (App wires this to PushSender.RemoveForDevice — stop its pushes).</summary>
    public Action<string>? OnDeviceRevoked { get; set; }

    /// <summary>Board browsing seam (App wires to SqliteBoardStore.List): the phone drawer's board list.</summary>
    public Func<IReadOnlyList<BoardRecord>>? ListBoards { get; set; }

    /// <summary>Board browsing seam (App wires to SqliteBoardStore.Get): fetch one saved board by name.</summary>
    public Func<string, BoardRecord?>? GetBoard { get; set; }

    /// <summary>F4 phone→PC share seam (App wires this to open/copy the item); copied onto each new session.</summary>
    public Action<string, string>? PhoneShareReceived { get; set; }

    /// <summary>Starts Kestrel (fire-and-forget — NEVER awaited on the Dispatcher). Idempotent.</summary>
    public void Start()
    {
        if (_app is not null) return;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders(); // Axon's Logger is the log; keep ASP.NET quiet
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.ListenAnyIP(_settings.RemotePort); // HTTP — text chat + the pre-trust cert download
                // HTTPS — the secure origin phones need for mic + Web Push. Only when a cert was minted; a
                // bind/cert failure must NOT take down the HTTP server, so it's guarded + best-effort.
                if (HttpsCert is { } cert)
                {
                    try { k.ListenAnyIP(_settings.RemoteHttpsPort, o => o.UseHttps(cert)); }
                    catch (Exception ex) { Logger.Error($"[Remote] HTTPS bind failed (HTTP still up): {ex.Message}"); }
                }
            });
            var app = builder.Build();
            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

            app.MapGet("/", () => Results.Content(PhonePage.Html, "text/html; charset=utf-8"));
            app.MapGet("/manifest.json", () => Results.Content(PhonePage.Manifest, "application/json"));
            app.MapGet("/sw.js", () => Results.Content(ServiceWorkerJs.Source, "text/javascript; charset=utf-8"));
            app.MapGet("/api/vapid", () => Results.Json(new { publicKey = GetVapidPublicKey?.Invoke() ?? "" }));
            app.MapGet("/icon-192.png", () => ServeAsset("icon-192.png", "image/png"));
            app.MapGet("/badge.png", () => ServeAsset("badge.png", "image/png"));

            // The phone fetches Axon's CA over HTTP (it can't trust HTTPS yet), installs + trusts it once,
            // then everything moves to HTTPS. .mobileconfig = one-tap iOS install; .cer = the raw fallback.
            app.MapGet("/ca.cer", () => CaCer is { } f
                ? Results.File(f(), "application/x-x509-ca-cert", "AxonLocalCA.cer")
                : Results.NotFound());
            app.MapGet("/pair/ca.mobileconfig", () => CaMobileConfig is { } f
                ? Results.Content(f(), "application/x-apple-aspen-config")
                : Results.NotFound());

            // The SW's pushsubscriptionchange (Android) re-subscribes WITHOUT the page open — authenticate the
            // bearer it kept in IndexedDB, then store the fresh subscription.
            app.MapPost("/api/push/resub", async (HttpContext ctx) =>
            {
                var b = await System.Text.Json.JsonSerializer.DeserializeAsync<ResubRequest>(ctx.Request.Body, JsonCaseInsensitive);
                PairedDevice? dev = RemotePairing.Authenticate(b?.Token ?? "",
                    RemotePairing.DeserializeDevices(_settings.RemotePairedDevices));
                if (dev is null || b?.Sub is null)
                    return Results.StatusCode((int)HttpStatusCode.Unauthorized);
                StoreSubscription?.Invoke(dev.TokenHash, b.Sub.Endpoint ?? "", b.Sub.Keys?.P256dh ?? "", b.Sub.Keys?.Auth ?? "");
                return Results.Ok();
            });

            app.MapPost("/api/pair", async (HttpContext ctx) =>
            {
                // Case-INSENSITIVE: the phone sends camelCase ("code"); without this the PascalCase record
                // fields stay null and every pair reads as an empty code (the "rejected even though correct" bug).
                var body = await System.Text.Json.JsonSerializer.DeserializeAsync<PairRequest>(
                    ctx.Request.Body, JsonCaseInsensitive);
                string? code = body?.Code;
                string deviceName = string.IsNullOrWhiteSpace(body?.DeviceName) ? "Phone" : body!.DeviceName!.Trim();
                string deviceId = (body?.DeviceId ?? "").Trim();
                lock (_pairGate)
                {
                    // Diagnose precisely WHY a pair was rejected (without leaking the secret — first 2 chars only).
                    string presented = (code ?? "").Trim().ToUpperInvariant();
                    if (_pairing is not { } p)
                    {
                        Logger.Log($"[Remote] pair rejected: no pairing window open (presented '{Hint(presented)}')");
                        return Results.StatusCode((int)HttpStatusCode.Forbidden);
                    }
                    if (!RemotePairing.CodeStillValid(p.MintedUtc, DateTime.UtcNow))
                    {
                        Logger.Log($"[Remote] pair rejected: code expired ({(DateTime.UtcNow - p.MintedUtc).TotalMinutes:0.0} min old)");
                        return Results.StatusCode((int)HttpStatusCode.Forbidden);
                    }
                    if (!RemotePairing.CodeMatches(presented, p.Code))
                    {
                        Logger.Log($"[Remote] pair rejected: code mismatch (got '{Hint(presented)}', expected '{Hint(p.Code)}')");
                        return Results.StatusCode((int)HttpStatusCode.Forbidden);
                    }
                    _pairing = null; // single-use
                }
                string token = RemotePairing.MintToken();
                var device = new PairedDevice(deviceName, RemotePairing.TokenHash(token), DateTime.UtcNow, deviceId);
                // Replace (not append) the same phone's prior entry — kills the duplicate pile-up.
                _settings.RemotePairedDevices = RemotePairing.AddOrReplaceDevice(_settings.RemotePairedDevices, device);
                _persist();
                _ = _audit("remote.paired", deviceName);
                Logger.Info($"Phone paired: {deviceName}");
                DevicePaired?.Invoke(device);
                return Results.Json(new { token });
            });

            app.Map("/api/session", async (HttpContext ctx) =>
            {
                if (!ctx.WebSockets.IsWebSocketRequest)
                {
                    ctx.Response.StatusCode = 400;
                    return;
                }
                string token = ctx.Request.Query["token"].ToString();
                PairedDevice? device = RemotePairing.Authenticate(
                    token, RemotePairing.DeserializeDevices(_settings.RemotePairedDevices));
                if (device is null)
                {
                    ctx.Response.StatusCode = 401;
                    return;
                }
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                Logger.Log($"[Remote] session opened: {device.Name}");
                var session = new RemoteSessionService(ws, device, _runTurn, _synthesize, _sttFactory, _audit,
                    storeSub: (endpoint, p256dh, auth) => StoreSubscription?.Invoke(device.TokenHash, endpoint, p256dh, auth));
                // Wire the board_action handler that App registered before the session started.
                if (_pendingBoardActionHandler is { } handler)
                    session._boardActionHandler = handler;
                // Board browsing (the phone's boards drawer) — same seams on every transport.
                session.ListBoards = ListBoards;
                session.GetBoard = GetBoard;
                // F4 send-to-phone/PC — same seam on every transport.
                session.PhoneShareReceived = PhoneShareReceived;
                _activeSession = session;
                try { await session.RunAsync(ctx.RequestAborted); }
                finally
                {
                    if (ReferenceEquals(_activeSession, session)) _activeSession = null;
                    Logger.Log($"[Remote] session closed: {device.Name}");
                }
            });

            _app = app;
            _ = app.RunAsync(); // fire-and-forget; Kestrel owns its own threads
            Logger.Info($"Phone companion serving on port {_settings.RemotePort}");
        }
        catch (Exception ex)
        {
            Logger.Error($"Phone companion failed to start: {ex.Message}");
            _app = null;
        }
    }

    /// <summary>Fires when a phone completes pairing (the pairing window refreshes its device list).</summary>
    public event Action<PairedDevice>? DevicePaired;

    /// <summary>Arms a fresh single-use pairing code (called when the pairing window opens / refreshes).</summary>
    public string BeginPairing()
    {
        string code = RemotePairing.MintPairingCode();
        lock (_pairGate) _pairing = (code, DateTime.UtcNow);
        return code;
    }

    /// <summary>Disarms pairing (the window closed — consent ended).</summary>
    public void EndPairing()
    {
        lock (_pairGate) _pairing = null;
    }

    /// <summary>The stable DeviceId for the single RTC code-derived device entry (so re-registration replaces, never piles up).</summary>
    internal const string RtcDeviceId = "rtc";

    /// <summary>
    /// Registers the WebRTC code-derived bearer as a revocable paired device. The phone presents the
    /// HKDF(code)-derived auth token as its first DataChannel frame; <see cref="RtcSessionBridge"/> verifies that
    /// presented bearer against the device store exactly as the LAN /api/session path does — so this entry is what
    /// makes a valid RTC phone authenticate AND makes "Unpair device" actually revoke RTC (removing the hash fails
    /// the bridge's auth closed). Idempotent: keyed by the stable <see cref="RtcDeviceId"/>, re-registering the same
    /// code replaces the entry rather than duplicating it; a rotated code naturally supersedes the old token.
    /// Called at the pairing ceremony (PairPhoneWindow RTC path) — the consent moment — NOT on every startup, so a
    /// revoke sticks until the owner deliberately re-pairs.
    /// </summary>
    public void RegisterRtcDevice(string rawCode)
    {
        if (string.IsNullOrWhiteSpace(rawCode)) return;
        string tokenHash = RemotePairing.TokenHash(RtcPairing.DeriveAuthToken(rawCode));
        var device = new PairedDevice("Phone (Remote)", tokenHash, DateTime.UtcNow, RtcDeviceId);
        _settings.RemotePairedDevices = RemotePairing.AddOrReplaceDevice(_settings.RemotePairedDevices, device);
        _persist();
        _ = _audit("remote.rtc.registered", device.Name);
        Logger.Log("[Remote] RTC device registered (code-derived bearer is now revocable)");
        DevicePaired?.Invoke(device);
    }

    /// <summary>Removes a paired device and persists; audited.</summary>
    public void RevokeDevice(string tokenHash, string name)
    {
        _settings.RemotePairedDevices = RemotePairing.RemoveDevice(_settings.RemotePairedDevices, tokenHash);
        _persist();
        OnDeviceRevoked?.Invoke(tokenHash); // also drop its push subscription — a revoked phone must go silent
        _ = _audit("remote.revoked", name);
        Logger.Info($"Phone unpaired: {name}");
    }

    /// <summary>
    /// Confirmation routing: when a remote turn is mid-flight on a live session, dangerous-tool confirmations
    /// go to the PHONE (or are remote-denied for the PC-only review tools). False ⇒ not a remote turn — the
    /// island/desktop flow proceeds as usual.
    /// </summary>
    public bool TryRouteConfirmation(ConfirmationRequest req, TaskCompletionSource<bool> tcs) =>
        _activeSession?.TryRouteConfirmation(req, tcs) == true;

    /// <summary>Pushes a glass-box activity line to the active phone session (no-op when none). Best-effort.</summary>
    public void PushActivity(string text) => _activeSession?.PushActivity(text);

    /// <summary>
    /// Pushes a pre-serialised board_data frame to the active phone session (no-op when none). Best-effort.
    /// The frame JSON is already a {t:'board_data', json:...} envelope produced by the BoardHost multiplexer.
    /// </summary>
    public void PushBoardDataToAll(string frameJson) => _activeSession?.PushBoardData(frameJson);

    /// <summary>
    /// F4 send_to_phone over LAN: pushes an item to the active session's tray. Returns false when no LAN
    /// session is active — the honest "phone isn't connected" signal, never a silent queue.
    /// </summary>
    public bool PushPhoneItem(string kind, string value) => _activeSession?.PushPhoneItem(kind, value) ?? false;

    /// <summary>
    /// Callback wired by App to handle board actions arriving from the phone session.
    /// </summary>
    public Action<BoardAction>? OnBoardAction
    {
        get => _activeSession?._boardActionHandler;
        set
        {
            // Store for future sessions too — assigned when session starts (see MapGet /api/session).
            _pendingBoardActionHandler = value;
            if (_activeSession is { } s) s._boardActionHandler = value;
        }
    }
    private Action<BoardAction>? _pendingBoardActionHandler;

    public async ValueTask DisposeAsync()
    {
        if (_app is { } app)
        {
            _app = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await app.StopAsync(cts.Token);
            }
            catch { }
            try { await app.DisposeAsync(); } catch { }
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonCaseInsensitive =
        new() { PropertyNameCaseInsensitive = true };

    private static IResult ServeAsset(string name, string contentType)
    {
        try
        {
            string path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", name);
            return System.IO.File.Exists(path)
                ? Results.File(System.IO.File.ReadAllBytes(path), contentType)
                : Results.NotFound();
        }
        catch { return Results.NotFound(); }
    }

    private sealed record PairRequest(string? Code, string? DeviceName, string? DeviceId);
    private sealed record ResubRequest(string? Token, ResubSub? Sub);
    private sealed record ResubSub(string? Endpoint, ResubKeys? Keys);
    private sealed record ResubKeys(string? P256dh, string? Auth);

    /// <summary>A 2-char hint of a code for diagnostics — enough to spot a mismatch, not enough to leak it.</summary>
    private static string Hint(string code) => code.Length >= 2 ? code[..2] + "…" : "(empty)";
}
