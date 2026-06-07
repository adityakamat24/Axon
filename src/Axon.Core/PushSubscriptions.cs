using System.Text.Json;

namespace Axon.Core;

/// <summary>
/// One phone's Web Push subscription, bound to its paired device by <paramref name="TokenHash"/>. The three
/// fields are exactly what the browser's PushSubscription.toJSON() yields (endpoint = the FCM/Apple/Mozilla
/// relay URL we POST to; p256dh = device ECDH public key; auth = device 16-byte secret).
/// </summary>
public sealed record PushSubscriptionRecord(string TokenHash, string Endpoint, string P256dh, string Auth);

/// <summary>
/// PURE bookkeeping for stored push subscriptions (the DPAPI'd RemotePushSubscriptions settings field). One
/// subscription per paired device (keyed by TokenHash) so re-subscribing replaces, never piles up; removed when
/// the push service reports the endpoint dead (404/410). No I/O — fully unit-testable.
/// </summary>
public static class PushSubscriptions
{
    public static string Serialize(IReadOnlyList<PushSubscriptionRecord> subs) => JsonSerializer.Serialize(subs);

    public static IReadOnlyList<PushSubscriptionRecord> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<PushSubscriptionRecord>();
        try { return JsonSerializer.Deserialize<List<PushSubscriptionRecord>>(json) ?? new(); }
        catch { return Array.Empty<PushSubscriptionRecord>(); }
    }

    /// <summary>Adds or replaces the subscription for a device (keyed by TokenHash).</summary>
    public static string AddOrReplace(string? existingJson, PushSubscriptionRecord sub)
    {
        var list = Deserialize(existingJson).Where(s => s.TokenHash != sub.TokenHash).ToList();
        if (!string.IsNullOrWhiteSpace(sub.Endpoint))
            list.Add(sub);
        return Serialize(list);
    }

    /// <summary>Removes a subscription by its endpoint (used when the push service prunes it via 404/410).</summary>
    public static string RemoveByEndpoint(string? existingJson, string endpoint)
    {
        var list = Deserialize(existingJson).Where(s => s.Endpoint != endpoint).ToList();
        return Serialize(list);
    }

    /// <summary>Removes a device's subscription when the device is unpaired/revoked.</summary>
    public static string RemoveByTokenHash(string? existingJson, string tokenHash)
    {
        var list = Deserialize(existingJson).Where(s => s.TokenHash != tokenHash).ToList();
        return Serialize(list);
    }
}
