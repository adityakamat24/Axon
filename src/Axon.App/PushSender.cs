using System.Net;
using System.Text.Json;
using Axon.Core;
using WebPush;

namespace Axon;

/// <summary>
/// Sends Web Push notifications to paired phones — the channel that lets Axon REACH OUT (reminders/timers,
/// build-done, proactive turns) even when the PWA is closed. $0: the browser's own push endpoint (FCM/Apple/
/// Mozilla) is the relay; we just POST an encrypted payload signed with our one VAPID keypair. The WebPush lib
/// handles the aes128gcm/ECDH/HKDF crypto. Best-effort + self-healing: a 404/410 means the subscription is dead
/// and is pruned automatically. The PC island stays the source of truth; phone push is a mirror.
/// </summary>
public sealed class PushSender
{
    private readonly AppSettings _settings;
    private readonly Func<string, string, Task> _audit; // (action, scope)
    private readonly Action _persist;
    private readonly object _gate = new();
    private readonly WebPushClient _client = new();

    /// <summary>Test seam: returns true if the subscription should be pruned (dead). Null ⇒ real network send.</summary>
    internal Func<PushSubscriptionRecord, string, Task<bool>>? TrySendOverride;

    public PushSender(AppSettings settings, Func<string, string, Task> audit, Action? persist = null)
    {
        _settings = settings;
        _audit = audit;
        _persist = persist ?? (() => settings.Save());
    }

    /// <summary>The VAPID public key the PWA needs for PushManager.subscribe(); generated lazily.</summary>
    public string PublicKey { get { EnsureKeys(); return _settings.VapidPublicKey; } }

    /// <summary>Generates the VAPID keypair ONCE and persists it. Never regenerate (it invalidates all subs).</summary>
    public void EnsureKeys()
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(_settings.VapidPublicKey) && !string.IsNullOrWhiteSpace(_settings.VapidPrivateKey))
                return;
            VapidDetails keys = VapidHelper.GenerateVapidKeys();
            _settings.VapidPublicKey = keys.PublicKey;
            _settings.VapidPrivateKey = keys.PrivateKey;
            _persist();
            Logger.Log("[Push] generated VAPID keypair");
        }
    }

    /// <summary>Stores (or replaces) a device's push subscription, bound to its paired-device token hash.</summary>
    public void Store(string tokenHash, string endpoint, string p256dh, string auth)
    {
        lock (_gate)
        {
            _settings.RemotePushSubscriptions = PushSubscriptions.AddOrReplace(
                _settings.RemotePushSubscriptions, new PushSubscriptionRecord(tokenHash, endpoint, p256dh, auth));
            _persist();
        }
        _ = _audit("remote.push_subscribed", "phone");
        Logger.Log("[Push] subscription stored");
    }

    /// <summary>Drops a device's subscription (called when the device is revoked).</summary>
    public void RemoveForDevice(string tokenHash)
    {
        lock (_gate)
        {
            _settings.RemotePushSubscriptions = PushSubscriptions.RemoveByTokenHash(_settings.RemotePushSubscriptions, tokenHash);
            _persist();
        }
    }

    /// <summary>Pushes a notification to every paired phone; returns how many were delivered (0 = none set up).
    /// Never throws; prunes dead subs as it goes.</summary>
    public async Task<int> SendAsync(string title, string body)
    {
        if (string.IsNullOrWhiteSpace(_settings.VapidPrivateKey))
            return 0; // not configured (companion never enabled)
        var subs = PushSubscriptions.Deserialize(_settings.RemotePushSubscriptions);
        if (subs.Count == 0)
            return 0;

        string payload = BuildPayload(title, body, "/");
        var dead = new List<string>();
        int delivered = 0;
        foreach (PushSubscriptionRecord s in subs)
        {
            try
            {
                bool prune = TrySendOverride is { } o ? await o(s, payload) : await RealSendAsync(s, payload);
                if (prune) dead.Add(s.Endpoint); else delivered++;
            }
            catch (Exception ex) { Logger.Log($"[Push] send failed (subscription kept): {ex.Message}"); }
        }
        if (dead.Count > 0)
        {
            lock (_gate)
            {
                foreach (string ep in dead)
                    _settings.RemotePushSubscriptions = PushSubscriptions.RemoveByEndpoint(_settings.RemotePushSubscriptions, ep);
                _persist();
            }
            _ = _audit("remote.push_pruned", $"{dead.Count} dead");
        }
        _ = _audit("remote.push", "phone");
        return delivered;
    }

    private async Task<bool> RealSendAsync(PushSubscriptionRecord s, string payload)
    {
        var sub = new WebPush.PushSubscription(s.Endpoint, s.P256dh, s.Auth);
        var vapid = new VapidDetails("mailto:adityakamat007@gmail.com", _settings.VapidPublicKey, _settings.VapidPrivateKey);
        try
        {
            await _client.SendNotificationAsync(sub, payload, vapid);
            return false;
        }
        catch (WebPushException ex)
        {
            int code = (int)ex.StatusCode;
            if (ShouldPrune(code)) { Logger.Log($"[Push] pruning dead subscription ({code})"); return true; }
            Logger.Log($"[Push] push rejected {code}: {ex.Message}");
            return false;
        }
    }

    /// <summary>404 Not Found / 410 Gone ⇒ the subscription is permanently dead (uninstalled / cleared / rotated).</summary>
    internal static bool ShouldPrune(int statusCode) => statusCode is 404 or 410;

    /// <summary>
    /// The notification payload — DUAL-FORMAT so it renders everywhere: top-level declarative `web_push:8030`
    /// + `notification{}` (Safari/iOS 18.4+ native), AND classic `title/body/url` fields our service worker
    /// reads (Android + older iOS). One payload, both code paths.
    /// </summary>
    internal static string BuildPayload(string title, string body, string url)
    {
        var obj = new
        {
            web_push = 8030,
            notification = new
            {
                title,
                body,
                navigate = url,
                icon = "/icon-192.png",
                badge = "/badge.png",
            },
            // Classic fields read by our SW's push handler (fallback path):
            title,
            body,
            url,
        };
        return JsonSerializer.Serialize(obj);
    }
}
