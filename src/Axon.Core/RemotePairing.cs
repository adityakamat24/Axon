using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Axon.Core;

/// <summary>A paired phone/device: only the token HASH is stored (the bearer lives on the device).
/// <paramref name="DeviceId"/> is a STABLE per-phone id (kept in the phone's localStorage) so re-pairing the
/// same phone REPLACES its entry instead of piling up duplicates. Empty for legacy entries.</summary>
public sealed record PairedDevice(string Name, string TokenHash, DateTime CreatedUtc, string DeviceId = "");

/// <summary>
/// PURE crypto + bookkeeping for phone pairing (§12-grade): 256-bit bearer tokens minted at pairing, only
/// their SHA-256 stored at rest (the settings field is additionally DPAPI-protected), constant-time
/// verification, short-TTL single-use pairing codes that exist only while the pairing window is open.
/// No I/O — fully unit-testable.
/// </summary>
public static class RemotePairing
{
    public static readonly TimeSpan CodeTtl = TimeSpan.FromMinutes(5);

    /// <summary>A fresh 256-bit bearer token (base64url, no padding) — shown once, never stored raw.</summary>
    public static string MintToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    /// <summary>SHA-256 of a token, lowercase hex — the only form persisted.</summary>
    public static string TokenHash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token ?? ""))).ToLowerInvariant();

    /// <summary>Constant-time check of a presented bearer against a stored hash.</summary>
    public static bool Verify(string presentedToken, string storedHash)
    {
        if (string.IsNullOrEmpty(presentedToken) || string.IsNullOrEmpty(storedHash))
            return false;
        byte[] presented = Encoding.UTF8.GetBytes(TokenHash(presentedToken));
        byte[] stored = Encoding.UTF8.GetBytes(storedHash.ToLowerInvariant());
        return presented.Length == stored.Length && CryptographicOperations.FixedTimeEquals(presented, stored);
    }

    /// <summary>Finds the matching device for a presented bearer (constant-time per candidate), or null.</summary>
    public static PairedDevice? Authenticate(string presentedToken, IReadOnlyList<PairedDevice> devices)
    {
        PairedDevice? match = null;
        foreach (PairedDevice d in devices) // check ALL (no early exit) — uniform timing
            if (Verify(presentedToken, d.TokenHash))
                match = d;
        return match;
    }

    /// <summary>A 6-character pairing code (unambiguous alphabet — no 0/O/1/I) for the QR + manual entry.</summary>
    public static string MintPairingCode()
    {
        const string alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
        Span<byte> bytes = stackalloc byte[6];
        RandomNumberGenerator.Fill(bytes);
        var sb = new StringBuilder(6);
        foreach (byte b in bytes)
            sb.Append(alphabet[b % alphabet.Length]);
        return sb.ToString();
    }

    /// <summary>Whether a pairing code minted at <paramref name="mintedUtc"/> is still inside its TTL.</summary>
    public static bool CodeStillValid(DateTime mintedUtc, DateTime nowUtc) =>
        nowUtc - mintedUtc >= TimeSpan.Zero && nowUtc - mintedUtc <= CodeTtl;

    /// <summary>Codes compare case-insensitively and in constant time (they're short-lived but still secrets).</summary>
    public static bool CodeMatches(string presented, string expected)
    {
        byte[] a = Encoding.UTF8.GetBytes((presented ?? "").Trim().ToUpperInvariant());
        byte[] b = Encoding.UTF8.GetBytes((expected ?? "").Trim().ToUpperInvariant());
        return a.Length == b.Length && a.Length > 0 && CryptographicOperations.FixedTimeEquals(a, b);
    }

    // ── device-list persistence (the JSON that lives DPAPI-protected in settings) ──

    public static string SerializeDevices(IReadOnlyList<PairedDevice> devices) =>
        JsonSerializer.Serialize(devices);

    public static IReadOnlyList<PairedDevice> DeserializeDevices(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<PairedDevice>();
        try { return JsonSerializer.Deserialize<List<PairedDevice>>(json) ?? new List<PairedDevice>(); }
        catch { return Array.Empty<PairedDevice>(); }
    }

    public static string AddDevice(string? existingJson, PairedDevice device)
    {
        var list = DeserializeDevices(existingJson).ToList();
        list.Add(device);
        return SerializeDevices(list);
    }

    /// <summary>
    /// Adds a device, REPLACING any prior entry for the same phone so re-pairing never piles up duplicates:
    /// matched by stable DeviceId when present, else by Name among id-less (legacy) entries. The new entry
    /// carries the current token; the old token is implicitly revoked.
    /// </summary>
    public static string AddOrReplaceDevice(string? existingJson, PairedDevice device)
    {
        var list = DeserializeDevices(existingJson).Where(d => !IsSamePhone(d, device)).ToList();
        list.Add(device);
        return SerializeDevices(list);
    }

    private static bool IsSamePhone(PairedDevice existing, PairedDevice incoming) =>
        !string.IsNullOrEmpty(incoming.DeviceId)
            ? existing.DeviceId == incoming.DeviceId
            // legacy entries (no id): collapse same-name dupes left over from before stable ids
            : string.IsNullOrEmpty(existing.DeviceId) && existing.Name == incoming.Name;

    public static string RemoveDevice(string? existingJson, string tokenHash)
    {
        var list = DeserializeDevices(existingJson).Where(d => d.TokenHash != tokenHash).ToList();
        return SerializeDevices(list);
    }
}
