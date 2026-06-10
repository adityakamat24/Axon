using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Offline tests for RtcPairing: code generation, HKDF key derivation, AES-256-GCM
/// seal/open, and signaling-payload helpers.  No network, no SIPSorcery.
/// </summary>
public sealed class RtcPairingTests
{
    // ── Code generation ──────────────────────────────────────────────────────

    [Fact]
    public void GenerateCode_ProducesNonEmpty_Base32String()
    {
        string code = RtcPairing.GenerateCode();
        Assert.False(string.IsNullOrWhiteSpace(code));
        // Crockford Base32 alphabet (must MATCH RtcPairing.Base32Alphabet exactly): 0-9 plus A-Z minus
        // I, L, O, U. The earlier expected string was wrong twice over — it dropped the valid '0'/'1' (so
        // it failed whenever a code contained them) and wrongly allowed 'U' (which the generator never
        // emits). Keep this identical to the generator's alphabet.
        foreach (char c in code)
            Assert.True("0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(c),
                $"Unexpected char '{c}' in code '{code}'");
    }

    [Fact]
    public void GenerateCode_Is128Bits_EncodedLength()
    {
        // 128 bits / 5 bits-per-char = 26 chars (with partial last group = 26 chars)
        string code = RtcPairing.GenerateCode();
        Assert.True(code.Length >= 25 && code.Length <= 30,
            $"Expected ~26 chars for 128-bit code, got {code.Length}");
    }

    [Fact]
    public void GenerateCode_IsUnique_ForSuccessiveCalls()
    {
        string a = RtcPairing.GenerateCode();
        string b = RtcPairing.GenerateCode();
        Assert.NotEqual(a, b);
    }

    // ── FormatCode ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("ABCDEFGHIJKLMNOP", "ABCD-EFGH-IJKL-MNOP")]
    [InlineData("ABCD", "ABCD")]
    [InlineData("ABCDE", "ABCD-E")]
    [InlineData("", "")]
    public void FormatCode_InsertsExpectedDashes(string input, string expected)
    {
        Assert.Equal(expected, RtcPairing.FormatCode(input));
    }

    // ── NormalizeCode ───────────────────────────────────────────────────────

    [Fact]
    public void NormalizeCode_RemovesDashesAndUppercases()
    {
        Assert.Equal("ABCDEFGH", RtcPairing.NormalizeCode("abcd-efgh"));
        Assert.Equal("ABCDEFGH", RtcPairing.NormalizeCode("ABCD EFGH"));
        Assert.Equal("ABCD", RtcPairing.NormalizeCode("  abcd  "));
    }

    // ── CodeHash ────────────────────────────────────────────────────────────

    [Fact]
    public void CodeHash_IsDeterministic_AndLowercaseHex()
    {
        string code = "TESTCODE";
        string h1 = RtcPairing.CodeHash(code);
        string h2 = RtcPairing.CodeHash(code);
        Assert.Equal(h1, h2);
        Assert.Equal(64, h1.Length); // SHA-256 = 32 bytes = 64 hex chars
        Assert.Equal(h1.ToLowerInvariant(), h1);
    }

    [Fact]
    public void CodeHash_IsCaseInsensitive_ToInput()
    {
        // Same code, different case → same hash (normalized before hashing)
        string lower = RtcPairing.CodeHash("abcd");
        string upper = RtcPairing.CodeHash("ABCD");
        Assert.Equal(lower, upper);
    }

    [Fact]
    public void CodeHash_DiffersFromCode()
    {
        // The raw code is NOT the hash
        string code = RtcPairing.GenerateCode();
        string hash = RtcPairing.CodeHash(code);
        Assert.NotEqual(code, hash);
    }

    // ── HKDF derivation ─────────────────────────────────────────────────────

    [Fact]
    public void DeriveSignalingKey_IsDeterministic_32Bytes()
    {
        string code = "TESTPAIRINGCODE1";
        byte[] k1 = RtcPairing.DeriveSignalingKey(code);
        byte[] k2 = RtcPairing.DeriveSignalingKey(code);
        Assert.Equal(32, k1.Length);
        Assert.Equal(k1, k2);
    }

    [Fact]
    public void DeriveSignalingKey_DiffersFromAuthToken()
    {
        string code = RtcPairing.GenerateCode();
        byte[] sigKey = RtcPairing.DeriveSignalingKey(code);
        string authToken = RtcPairing.DeriveAuthToken(code);

        // Convert base64url → standard base64 with correct padding
        string b64 = authToken.Replace('-', '+').Replace('_', '/');
        int pad = (4 - b64.Length % 4) % 4;
        b64 += new string('=', pad);
        byte[] authBytes = Convert.FromBase64String(b64);

        // Different info strings → different output
        Assert.False(sigKey.SequenceEqual(authBytes),
            "Signaling key and auth token must differ (different HKDF info)");
    }

    [Fact]
    public void DeriveSignalingKey_IsCaseInsensitive_ToInput()
    {
        byte[] k1 = RtcPairing.DeriveSignalingKey("abcd");
        byte[] k2 = RtcPairing.DeriveSignalingKey("ABCD");
        Assert.Equal(k1, k2);
    }

    [Fact]
    public void DeriveAuthToken_IsBase64Url_NonEmpty()
    {
        string code = RtcPairing.GenerateCode();
        string token = RtcPairing.DeriveAuthToken(code);
        Assert.False(string.IsNullOrWhiteSpace(token));
        // base64url: no +/=
        Assert.DoesNotContain("+", token);
        Assert.DoesNotContain("/", token);
        Assert.DoesNotContain("=", token);
    }

    [Fact]
    public void DeriveAuthToken_IsDeterministic()
    {
        string code = "STABLE_CODE_XYZ";
        Assert.Equal(RtcPairing.DeriveAuthToken(code), RtcPairing.DeriveAuthToken(code));
    }

    [Fact]
    public void DifferentCodes_ProduceDifferentKeys()
    {
        string c1 = RtcPairing.GenerateCode();
        string c2 = RtcPairing.GenerateCode();
        Assert.NotEqual(
            RtcPairing.DeriveSignalingKey(c1),
            RtcPairing.DeriveSignalingKey(c2));
    }

    // ── AES-256-GCM seal/open ────────────────────────────────────────────────

    [Fact]
    public void SealOpen_Roundtrip_Succeeds()
    {
        byte[] key = RandomBytes(32);
        byte[] plaintext = Encoding.UTF8.GetBytes("Hello, WebRTC!");
        byte[] sealed_ = RtcPairing.Seal(key, plaintext);
        byte[]? opened = RtcPairing.Open(key, sealed_);
        Assert.NotNull(opened);
        Assert.Equal(plaintext, opened);
    }

    [Fact]
    public void SealOpen_EmptyPlaintext_Roundtrip()
    {
        byte[] key = RandomBytes(32);
        byte[] sealed_ = RtcPairing.Seal(key, Array.Empty<byte>());
        byte[]? opened = RtcPairing.Open(key, sealed_);
        Assert.NotNull(opened);
        Assert.Empty(opened);
    }

    [Fact]
    public void Open_WrongKey_ReturnsNull()
    {
        byte[] key = RandomBytes(32);
        byte[] wrongKey = RandomBytes(32);
        byte[] sealed_ = RtcPairing.Seal(key, Encoding.UTF8.GetBytes("secret"));
        byte[]? opened = RtcPairing.Open(wrongKey, sealed_);
        Assert.Null(opened);
    }

    [Fact]
    public void Open_TamperedCiphertext_ReturnsNull()
    {
        byte[] key = RandomBytes(32);
        byte[] sealed_ = RtcPairing.Seal(key, Encoding.UTF8.GetBytes("tamper me"));
        // Flip a bit in the ciphertext (after the 12-byte nonce)
        sealed_[15] ^= 0xFF;
        Assert.Null(RtcPairing.Open(key, sealed_));
    }

    [Fact]
    public void Open_TamperedTag_ReturnsNull()
    {
        byte[] key = RandomBytes(32);
        byte[] plaintext = Encoding.UTF8.GetBytes("tag tamper test");
        byte[] sealed_ = RtcPairing.Seal(key, plaintext);
        // Flip a bit in the auth tag (last 16 bytes)
        sealed_[^1] ^= 0x01;
        Assert.Null(RtcPairing.Open(key, sealed_));
    }

    [Fact]
    public void Open_TruncatedInput_ReturnsNull()
    {
        byte[] key = RandomBytes(32);
        byte[] sealed_ = RtcPairing.Seal(key, Encoding.UTF8.GetBytes("truncate me"));
        Assert.Null(RtcPairing.Open(key, sealed_[..10]));
    }

    [Fact]
    public void Open_NullOrBadKey_ReturnsNull()
    {
        byte[] sealed_ = RtcPairing.Seal(RandomBytes(32), new byte[1]);
        Assert.Null(RtcPairing.Open(null!, sealed_));
        Assert.Null(RtcPairing.Open(new byte[16], sealed_)); // wrong key size
    }

    [Fact]
    public void Seal_ProducesUniqueNonces_PerCall()
    {
        byte[] key = RandomBytes(32);
        byte[] plain = Encoding.UTF8.GetBytes("same plaintext");
        byte[] s1 = RtcPairing.Seal(key, plain);
        byte[] s2 = RtcPairing.Seal(key, plain);
        // Different nonces → different sealed blobs
        Assert.False(s1.SequenceEqual(s2), "Two seals of the same plaintext must differ (random nonce)");
    }

    // ── Signaling helpers ────────────────────────────────────────────────────

    [Fact]
    public void SealSignaling_OpenSignaling_Roundtrip()
    {
        string code = RtcPairing.GenerateCode();
        // Use camelCase options to match RtcPairing's internal JSON serialization policy
        var opts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var payload = new TestPayload { Kind = "sdp", Sdp = "v=0\r\n..." };
        string json = JsonSerializer.Serialize(payload, opts);  // {"kind":"sdp","sdp":"v=0\r\n..."}

        byte[] sealed_ = RtcPairing.SealSignaling(code, json);
        TestPayload? opened = RtcPairing.OpenSignaling<TestPayload>(code, sealed_);

        Assert.NotNull(opened);
        Assert.Equal("sdp", opened!.Kind);
        Assert.Equal("v=0\r\n...", opened.Sdp);
    }

    [Fact]
    public void OpenSignaling_WrongCode_ReturnsDefault()
    {
        string code = RtcPairing.GenerateCode();
        string wrongCode = RtcPairing.GenerateCode();
        byte[] sealed_ = RtcPairing.SealSignaling(code, "{\"kind\":\"sdp\"}");
        var result = RtcPairing.OpenSignaling<TestPayload>(wrongCode, sealed_);
        Assert.Null(result); // wrong key → authentication failure
    }

    [Fact]
    public void OpenSignaling_MalformedJson_ReturnsDefault()
    {
        string code = RtcPairing.GenerateCode();
        byte[] key = RtcPairing.DeriveSignalingKey(code);
        byte[] badJson = Encoding.UTF8.GetBytes("not json {{{{");
        byte[] sealed_ = RtcPairing.Seal(key, badJson);
        var result = RtcPairing.OpenSignaling<TestPayload>(code, sealed_);
        Assert.Null(result);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static byte[] RandomBytes(int count)
    {
        var b = new byte[count];
        RandomNumberGenerator.Fill(b);
        return b;
    }

    private sealed class TestPayload
    {
        public string? Kind { get; set; }
        public string? Sdp { get; set; }
    }
}
