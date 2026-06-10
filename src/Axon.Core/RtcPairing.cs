using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Axon.Core;

/// <summary>
/// Pure crypto helpers for the WebRTC phone transport (Phase A).
///
/// DESIGN OVERVIEW
/// ---------------
/// A 128-bit random pairing code is displayed as base32 in groups of 4 (e.g. "ABCD-EFGH-IJKL-MNOP")
/// for QR display and manual entry.  The relay NEVER sees the raw code:
///
///   • codeHash = SHA-256(UTF-8(code)) — used as the relay's channel key.  Even if the relay
///     is compromised, it cannot derive the encryption keys, since those require the raw code.
///
///   • signalingKey = HKDF-SHA-256(ikm: code, salt: "axon-rtc-v1", info: "signaling-aes-key", 32 bytes)
///     Used as AES-256-GCM key for sealing signaling payloads.  Nonce is 12-byte random, prepended.
///
///   • authToken = HKDF-SHA-256(ikm: code, salt: "axon-rtc-v1", info: "auth-token", 32 bytes)
///     A shared secret the phone uses as its bearer token for the app-level session auth check
///     (the DataChannel E2E does NOT skip the existing app-level token auth).  Encoded base64url.
///
/// AES-256-GCM seal layout: [12-byte nonce][ciphertext][16-byte auth tag]
/// All strings are UTF-8.
///
/// This class is pure (no I/O), heavily unit-tested, and lives in Axon.Core so both the App and
/// future shared components can use it without a circular reference.
/// </summary>
public static class RtcPairing
{
    // Crockford Base32 alphabet: 10 digits + 22 letters (no I, L, O, U — unambiguous for QR + manual entry).
    // Exactly 32 symbols so each 5-bit group maps cleanly to one character.
    private const string Base32Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int CodeBytes = 16;    // 128-bit pairing code
    private const int GroupSize = 4;     // display groups: "XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX"
    private const int NonceSize = 12;    // AES-256-GCM standard nonce
    private const int TagSize = 16;      // AES-256-GCM auth tag
    private const int KeySize = 32;      // AES-256

    private static readonly byte[] HkdfSalt = Encoding.UTF8.GetBytes("axon-rtc-v1");
    private static readonly byte[] SignalingKeyInfo = Encoding.UTF8.GetBytes("signaling-aes-key");
    private static readonly byte[] AuthTokenInfo = Encoding.UTF8.GetBytes("auth-token");

    // ── Code generation ──────────────────────────────────────────────────────

    /// <summary>
    /// Generates a fresh 128-bit pairing code encoded as base32.
    /// Returned as a flat base32 string (no dashes) — call <see cref="FormatCode"/> for display.
    /// </summary>
    public static string GenerateCode()
    {
        Span<byte> raw = stackalloc byte[CodeBytes];
        RandomNumberGenerator.Fill(raw);
        return EncodeBase32(raw);
    }

    /// <summary>Formats a raw base32 code into dash-separated groups of 4 for QR / display.</summary>
    public static string FormatCode(string rawCode)
    {
        if (string.IsNullOrEmpty(rawCode)) return rawCode;
        rawCode = rawCode.ToUpperInvariant();
        var sb = new StringBuilder();
        for (int i = 0; i < rawCode.Length; i++)
        {
            if (i > 0 && i % GroupSize == 0) sb.Append('-');
            sb.Append(rawCode[i]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Strips dashes/spaces and uppercases a user-entered or stored code, making it
    /// canonical for use in key derivation and hash computation.
    /// </summary>
    public static string NormalizeCode(string code) =>
        (code ?? "").Replace("-", "").Replace(" ", "").ToUpperInvariant().Trim();

    // ── Channel hash (relay key — never exposes the raw code) ───────────────

    /// <summary>
    /// Returns the hex-encoded SHA-256 of the canonical code.
    /// This is the relay's channel id: <c>wss://host/pair/{codeHash}</c>.
    /// The relay can see the hash but CANNOT reverse it to the code or derive keys from it.
    /// </summary>
    public static string CodeHash(string rawCode)
    {
        string canonical = NormalizeCode(rawCode);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // ── HKDF key derivation ─────────────────────────────────────────────────

    /// <summary>
    /// Derives the AES-256-GCM key used to seal/open signaling payloads.
    /// Both the PC and the phone derive the same key from the shared pairing code.
    /// </summary>
    public static byte[] DeriveSignalingKey(string rawCode) =>
        HkdfDerive(NormalizeCode(rawCode), SignalingKeyInfo);

    /// <summary>
    /// Derives a 32-byte shared auth token (encoded base64url) from the pairing code.
    /// The phone presents this as the bearer inside the first DataChannel frame,
    /// exactly as the existing WS transport verifies a bearer token.
    /// </summary>
    public static string DeriveAuthToken(string rawCode)
    {
        byte[] bytes = HkdfDerive(NormalizeCode(rawCode), AuthTokenInfo);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static byte[] HkdfDerive(string canonicalCode, byte[] info)
    {
        byte[] ikm = Encoding.UTF8.GetBytes(canonicalCode);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, KeySize, HkdfSalt, info);
    }

    // ── AES-256-GCM seal / open ─────────────────────────────────────────────

    /// <summary>
    /// Seals <paramref name="plaintext"/> with AES-256-GCM under <paramref name="key"/> (32 bytes).
    /// Layout: [12-byte nonce][ciphertext][16-byte auth tag].
    /// The nonce is randomly generated per call.
    /// </summary>
    public static byte[] Seal(byte[] key, byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(plaintext);
        if (key.Length != KeySize) throw new ArgumentException($"Key must be {KeySize} bytes.", nameof(key));

        byte[] nonce = new byte[NonceSize];
        RandomNumberGenerator.Fill(nonce);

        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagSize];

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);

        byte[] result = new byte[NonceSize + plaintext.Length + TagSize];
        nonce.CopyTo(result, 0);
        ciphertext.CopyTo(result, NonceSize);
        tag.CopyTo(result, NonceSize + plaintext.Length);
        return result;
    }

    /// <summary>
    /// Opens a sealed blob.  Returns null on authentication failure (tampering / wrong key / truncation).
    /// Never throws for bad data — hostile-input safe.
    /// </summary>
    public static byte[]? Open(byte[] key, byte[] sealed_)
    {
        if (key == null || key.Length != KeySize) return null;
        if (sealed_ == null || sealed_.Length < NonceSize + TagSize) return null;

        int ciphertextLen = sealed_.Length - NonceSize - TagSize;
        var nonce = sealed_.AsSpan(0, NonceSize);
        var ciphertext = sealed_.AsSpan(NonceSize, ciphertextLen);
        var tag = sealed_.AsSpan(NonceSize + ciphertextLen, TagSize);

        byte[] plaintext = new byte[ciphertextLen];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null; // authentication failure
        }
    }

    // ── Signaling-payload helpers ────────────────────────────────────────────

    /// <summary>
    /// Seals a JSON payload string with the signaling key derived from <paramref name="rawCode"/>.
    /// Returns the sealed bytes (nonce+ciphertext+tag).
    /// </summary>
    public static byte[] SealSignaling(string rawCode, string jsonPayload)
    {
        byte[] key = DeriveSignalingKey(rawCode);
        byte[] plain = Encoding.UTF8.GetBytes(jsonPayload);
        return Seal(key, plain);
    }

    /// <summary>
    /// Opens and deserializes a sealed signaling payload.
    /// Returns null if authentication failed or JSON is malformed.
    /// </summary>
    public static T? OpenSignaling<T>(string rawCode, byte[] sealed_)
    {
        byte[] key = DeriveSignalingKey(rawCode);
        byte[]? plain = Open(key, sealed_);
        if (plain == null) return default;
        try
        {
            return JsonSerializer.Deserialize<T>(plain, JsonOpts);
        }
        catch
        {
            return default;
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    // ── Internal base32 encoding ─────────────────────────────────────────────

    internal static string EncodeBase32(ReadOnlySpan<byte> data)
    {
        // Each byte provides bits; we consume 5 bits per base32 char.
        var sb = new StringBuilder(((data.Length * 8) + 4) / 5);
        int buffer = 0, bitsLeft = 0;
        foreach (byte b in data)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                bitsLeft -= 5;
                sb.Append(Base32Alphabet[(buffer >> bitsLeft) & 0x1F]);
            }
        }
        if (bitsLeft > 0)
            sb.Append(Base32Alphabet[(buffer << (5 - bitsLeft)) & 0x1F]);
        return sb.ToString();
    }
}
