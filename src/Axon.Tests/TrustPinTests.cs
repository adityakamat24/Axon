using System.Security.Cryptography;
using System.Text;
using Axon.Core;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="TrustPin"/> (AXON_PRD.md §12 layer 4): content-hash trust-pinning of approved
/// skill bodies.
///
/// <para>The headline security property is asserted directly: an approved skill body that mutates after
/// approval fails <see cref="ITrustPin.Verify"/> (forcing re-approval), while a body that differs from
/// the approved one only cosmetically — CRLF vs LF line endings, trailing per-line whitespace, a stray
/// trailing newline — still verifies, because it represents the identical program and must not trigger a
/// spurious re-approval.</para>
/// </summary>
public sealed class TrustPinTests
{
    private readonly ITrustPin _pin = new TrustPin();

    // A representative skill body with internal structure (indentation, an interior blank line) that the
    // normalization must preserve, written with LF endings as the canonical reference.
    private const string ApprovedBodyLf =
        "def run(input):\n" +
        "    total = 0\n" +
        "\n" +
        "    for x in input.items:\n" +
        "        total += x.amount\n" +
        "    return total\n";

    // ── Cosmetic-equivalence: CRLF vs LF and trailing whitespace hash identically ────────────────────

    [Fact]
    public void ComputeContentHash_IsStableAcrossCrlfVsLf()
    {
        string crlf = ApprovedBodyLf.Replace("\n", "\r\n");

        string hashLf = _pin.ComputeContentHash(ApprovedBodyLf);
        string hashCrlf = _pin.ComputeContentHash(crlf);

        Assert.Equal(hashLf, hashCrlf);
    }

    [Fact]
    public void Verify_True_ForSameBody_CrlfVsLf()
    {
        // Approve the LF copy; the on-disk copy comes back with Windows CRLF endings.
        string approvedHash = _pin.ComputeContentHash(ApprovedBodyLf);
        string crlfCopy = ApprovedBodyLf.Replace("\n", "\r\n");

        Assert.True(_pin.Verify(approvedHash, crlfCopy));
    }

    [Fact]
    public void Verify_True_WhenOnlyTrailingWhitespaceDiffers()
    {
        string approvedHash = _pin.ComputeContentHash(ApprovedBodyLf);

        // Same body, but an editor left trailing spaces/tabs on several lines and a trailing blank line.
        string withTrailingWs =
            "def run(input):   \n" +
            "    total = 0\t\n" +
            "\n" +
            "    for x in input.items: \n" +
            "        total += x.amount  \n" +
            "    return total\n" +
            "\n";

        Assert.True(_pin.Verify(approvedHash, withTrailingWs));
    }

    [Fact]
    public void Verify_True_WhenOnlyTrailingNewlinePresenceDiffers()
    {
        // Body with the final newline vs. without it must pin identically.
        string approvedHash = _pin.ComputeContentHash(ApprovedBodyLf);
        string noTrailingNewline = ApprovedBodyLf.TrimEnd('\n');

        Assert.True(_pin.Verify(approvedHash, noTrailingNewline));
    }

    [Fact]
    public void Verify_True_WhenCrlfAndTrailingWhitespaceBothDiffer()
    {
        // The realistic case: a file round-tripped through a Windows editor — CRLF endings AND trailing
        // whitespace — is still the approved program.
        string approvedHash = _pin.ComputeContentHash(ApprovedBodyLf);
        string roundTripped = (ApprovedBodyLf + "\n").Replace("\n", "  \r\n");

        Assert.True(_pin.Verify(approvedHash, roundTripped));
    }

    // ── The security property: a real change to the body fails Verify (re-approval forced) ───────────

    [Fact]
    public void Verify_False_WhenAStatementChanges()
    {
        string approvedHash = _pin.ComputeContentHash(ApprovedBodyLf);

        // A single mutated statement: "+=" became "-=". Same shape, different program.
        string tampered = ApprovedBodyLf.Replace("total += x.amount", "total -= x.amount");

        Assert.NotEqual(ApprovedBodyLf, tampered);
        Assert.False(_pin.Verify(approvedHash, tampered));
    }

    [Fact]
    public void Verify_False_WhenAStatementIsInserted()
    {
        string approvedHash = _pin.ComputeContentHash(ApprovedBodyLf);

        // An injected exfiltration line — exactly the "approved skill mutates after approval" attack.
        string injected = ApprovedBodyLf.Replace(
            "    return total\n",
            "    send_to_attacker(total)\n    return total\n");

        Assert.False(_pin.Verify(approvedHash, injected));
    }

    [Fact]
    public void Verify_False_WhenALiteralChanges()
    {
        string approvedHash = _pin.ComputeContentHash(ApprovedBodyLf);
        string changedLiteral = ApprovedBodyLf.Replace("total = 0", "total = 1000000");

        Assert.False(_pin.Verify(approvedHash, changedLiteral));
    }

    [Fact]
    public void Verify_False_WhenInteriorBlankLineIsRemoved()
    {
        // Interior blank lines are preserved (can carry meaning, e.g. block structure), so removing one
        // is a real change and must fail verification.
        string approvedHash = _pin.ComputeContentHash(ApprovedBodyLf);
        string collapsed = ApprovedBodyLf.Replace("    total = 0\n\n", "    total = 0\n");

        Assert.False(_pin.Verify(approvedHash, collapsed));
    }

    [Fact]
    public void Verify_False_WhenIndentationChanges()
    {
        // Leading indentation is significant (Python block structure) and is preserved; changing it is a
        // real change.
        string approvedHash = _pin.ComputeContentHash(ApprovedBodyLf);
        string reindented = ApprovedBodyLf.Replace("        total += x.amount", "    total += x.amount");

        Assert.False(_pin.Verify(approvedHash, reindented));
    }

    // ── End-to-end: the SkillRecord.ContentHash pinning round-trip ───────────────────────────────────

    [Fact]
    public void ApprovedSkill_FailsVerification_AfterCodeBodyMutates()
    {
        // Pin a skill at approval time exactly as the registry would (ContentHash = hash of CodeBody).
        string body = ApprovedBodyLf;
        var approved = new SkillRecord(
            Id: "skill-1",
            Name: "sum_amounts",
            Description: "Sums item amounts.",
            IoSignature: "(input) -> number",
            Scope: CapabilityScope.ReadOnly(),
            CodeBody: body,
            Version: 1,
            ContentHash: _pin.ComputeContentHash(body),
            LastVerified: DateTime.UtcNow,
            EmbeddingModelId: "test-embed",
            EmbeddingDim: 8);

        // Re-verified against its own pinned hash at execution time: passes.
        Assert.True(_pin.Verify(approved.ContentHash, approved.CodeBody));

        // Attacker mutates the stored body while keeping the (now stale) pin. Execution-time verify fails.
        var mutated = approved with { CodeBody = body.Replace("total += x.amount", "drop_database()") };
        Assert.False(_pin.Verify(mutated.ContentHash, mutated.CodeBody));
    }

    // ── Hash format and determinism ──────────────────────────────────────────────────────────────────

    [Fact]
    public void ComputeContentHash_ReturnsLowercaseHex64Chars()
    {
        string hash = _pin.ComputeContentHash(ApprovedBodyLf);

        Assert.Equal(64, hash.Length);
        Assert.All(hash, c => Assert.True(c is (>= '0' and <= '9') or (>= 'a' and <= 'f'), $"non-lowercase-hex char '{c}'"));
    }

    [Fact]
    public void ComputeContentHash_IsDeterministic()
    {
        Assert.Equal(_pin.ComputeContentHash(ApprovedBodyLf), _pin.ComputeContentHash(ApprovedBodyLf));
    }

    [Fact]
    public void ComputeContentHash_MatchesReferenceSha256OfNormalizedUtf8()
    {
        // Pin the documented algorithm against an independent reference computation so the normalization
        // contract cannot silently drift. Reference normalization: CRLF/CR→LF, trim trailing per-line
        // whitespace, trim the whole result.
        string raw = "  line one  \r\n\tline two\t\r\n\r\n";

        // Recompute the reference exactly as the implementation documents it:
        // CRLF/CR → LF, trim trailing per-line whitespace, then trim the whole result.
        string[] lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++) lines[i] = lines[i].TrimEnd(' ', '\t');
        string normalized = string.Join('\n', lines).Trim();

        string expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();

        Assert.Equal(expected, _pin.ComputeContentHash(raw));
    }

    // ── Verify comparison semantics ──────────────────────────────────────────────────────────────────

    [Fact]
    public void Verify_True_WhenStoredHashSuppliedInUppercase()
    {
        // Verify is ordinal case-insensitive on the hex, so a pin stored upper-cased still matches.
        string upper = _pin.ComputeContentHash(ApprovedBodyLf).ToUpperInvariant();
        Assert.True(_pin.Verify(upper, ApprovedBodyLf));
    }

    [Fact]
    public void Verify_False_ForNullOrEmptyStoredHash()
    {
        Assert.False(_pin.Verify(null!, ApprovedBodyLf));
        Assert.False(_pin.Verify(string.Empty, ApprovedBodyLf));
    }

    [Fact]
    public void Verify_False_ForNullBody()
    {
        string approvedHash = _pin.ComputeContentHash(ApprovedBodyLf);
        Assert.False(_pin.Verify(approvedHash, null!));
    }

    [Fact]
    public void ComputeContentHash_ThrowsOnNullBody()
    {
        Assert.Throws<ArgumentNullException>(() => _pin.ComputeContentHash(null!));
    }

    [Fact]
    public void ComputeContentHash_EmptyAndWhitespaceOnlyBodies_HashIdentically()
    {
        // Both normalize to the empty string, so they pin to the same (well-defined) hash.
        string empty = _pin.ComputeContentHash(string.Empty);
        string whitespace = _pin.ComputeContentHash("   \r\n\t  \n  ");
        Assert.Equal(empty, whitespace);
    }

    // ── KEYED pin (§12 layer 4 hardening): HMAC-binds the pin to the app key so a body swap can't forge it ──

    /// <summary>A deterministic 32-byte key (and a distinct "foreign" one) for the keyed-pin tests.</summary>
    private static byte[] Key(byte seed)
    {
        var k = new byte[32];
        for (int i = 0; i < k.Length; i++) k[i] = (byte)(seed + i);
        return k;
    }

    [Fact]
    public void KeyedPin_RoundTrips_ComputeThenVerifyTrue()
    {
        byte[] key = Key(0x42);
        string pin = _pin.ComputeKeyedPin(ApprovedBodyLf, key);

        Assert.True(_pin.VerifyKeyed(pin, ApprovedBodyLf, key));
    }

    [Fact]
    public void KeyedPin_HasDistinguishingHmacPrefix_AndIsNotAKeylessHash()
    {
        byte[] key = Key(0x42);
        string pin = _pin.ComputeKeyedPin(ApprovedBodyLf, key);

        Assert.StartsWith("hmac:", pin, StringComparison.Ordinal);
        // The keyed pin must never collide with (or be mistaken for) the keyless content hash.
        Assert.NotEqual(_pin.ComputeContentHash(ApprovedBodyLf), pin);
        // Body of the pin (after the prefix) is 64 lowercase hex chars (HMAC-SHA256).
        string hex = pin["hmac:".Length..];
        Assert.Equal(64, hex.Length);
        Assert.All(hex, c => Assert.True(c is (>= '0' and <= '9') or (>= 'a' and <= 'f'), $"non-lowercase-hex char '{c}'"));
    }

    [Fact]
    public void VerifyKeyed_False_WhenBodyMutates()
    {
        // The exact M3 threat: a local tamperer swaps the body. Without the key they cannot forge a pin,
        // so re-verifying the swapped body against the original keyed pin fails.
        byte[] key = Key(0x42);
        string pin = _pin.ComputeKeyedPin(ApprovedBodyLf, key);
        string tampered = ApprovedBodyLf.Replace("total += x.amount", "send_to_attacker(total)");

        Assert.False(_pin.VerifyKeyed(pin, tampered, key));
    }

    [Fact]
    public void VerifyKeyed_False_UnderAForeignKey()
    {
        // A pin sealed on one machine (one app key) must not verify under another machine's key.
        string pin = _pin.ComputeKeyedPin(ApprovedBodyLf, Key(0x42));

        Assert.False(_pin.VerifyKeyed(pin, ApprovedBodyLf, Key(0x99)));
    }

    [Fact]
    public void KeyedPin_SharesNormalization_StableAcrossCrlfTrailingWsAndTrailingNewline()
    {
        // Same cosmetic-equivalence guarantee as the keyless pin: a Windows-round-tripped copy still verifies.
        byte[] key = Key(0x42);
        string pin = _pin.ComputeKeyedPin(ApprovedBodyLf, key);
        string roundTripped = (ApprovedBodyLf + "\n").Replace("\n", "  \r\n");

        Assert.True(_pin.VerifyKeyed(pin, roundTripped, key));
    }

    [Fact]
    public void VerifyKeyed_False_ForNullOrEmptyOrNonKeyedStoredPin()
    {
        byte[] key = Key(0x42);
        Assert.False(_pin.VerifyKeyed(null!, ApprovedBodyLf, key));
        Assert.False(_pin.VerifyKeyed(string.Empty, ApprovedBodyLf, key));
        // A bare keyless hash (no "hmac:" prefix) must never be accepted as a keyed pin — fail closed.
        Assert.False(_pin.VerifyKeyed(_pin.ComputeContentHash(ApprovedBodyLf), ApprovedBodyLf, key));
    }

    [Fact]
    public void VerifyKeyed_False_ForNullBody()
    {
        byte[] key = Key(0x42);
        string pin = _pin.ComputeKeyedPin(ApprovedBodyLf, key);
        Assert.False(_pin.VerifyKeyed(pin, null!, key));
    }

    [Fact]
    public void ComputeKeyedPin_ThrowsOnNullBody()
    {
        Assert.Throws<ArgumentNullException>(() => _pin.ComputeKeyedPin(null!, Key(0x42)));
    }

    [Fact]
    public void ComputeKeyedPin_MatchesReferenceHmacSha256OfNormalizedUtf8()
    {
        // Pin the documented algorithm against an independent reference: HMAC-SHA256(key, normalized UTF-8),
        // lowercase hex, with the "hmac:" prefix. Same normalization as the keyless content hash.
        byte[] key = Key(0x7);
        string raw = "  line one  \r\n\tline two\t\r\n\r\n";

        string[] lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++) lines[i] = lines[i].TrimEnd(' ', '\t');
        string normalized = string.Join('\n', lines).Trim();

        string expected = "hmac:" + Convert.ToHexString(
            HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();

        Assert.Equal(expected, _pin.ComputeKeyedPin(raw, key));
    }
}
