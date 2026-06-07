using System.Security.Cryptography;
using System.Text;
using Axon.Core;

namespace Axon.Safety;

/// <summary>
/// Layer 4 of the §12 safety substrate (AXON_PRD.md): trust-pinning of approved skill bodies.
///
/// <para>When a human approves a synthesized skill, the approval is bound not to the skill's
/// <em>name</em> or <em>id</em> — both of which an attacker could keep stable while swapping the code
/// underneath — but to a SHA-256 hash of the skill's <see cref="SkillRecord.CodeBody"/>. Before the
/// skill is ever executed, the runtime recomputes the hash of the body it is about to run and compares
/// it to the pinned <see cref="SkillRecord.ContentHash"/>. If they differ, the body has mutated since
/// approval and execution is refused until a human re-approves it. This is the mechanism that makes
/// "an approved skill cannot silently mutate" (Skills.cs) a checkable property rather than a hope.</para>
///
/// <para><b>Why a normalized hash, not a raw byte hash.</b> A skill body is text, and text picks up
/// cosmetically-meaningless differences that must NOT be treated as tampering: a file round-tripped
/// through a Windows editor gains CRLF line endings; a paste through a different tool keeps LF; an
/// editor may add or strip trailing whitespace on a line or a trailing newline at end of file. If we
/// hashed raw bytes, any of these would flip the hash and force a spurious re-approval even though the
/// program the body represents is byte-for-byte identical after parsing. Hashing a <em>canonical</em>
/// form instead means two bodies that are identical up to these cosmetic differences pin to the same
/// hash, while any change to an actual token — a renamed call, a changed literal, an added statement —
/// changes the canonical form and therefore the hash.</para>
///
/// <para><b>Normalization is deliberately conservative.</b> It only collapses differences that cannot
/// change program meaning in any line-oriented source language. It does NOT, for example, collapse
/// runs of internal whitespace, lower-case identifiers, strip comments, or re-indent — all of which
/// could mask a semantically meaningful change and weaken the security guarantee. The exact, ordered
/// transform (see <see cref="ComputeContentHash"/>) is:</para>
/// <list type="number">
///   <item>Normalize all line endings to <c>\n</c>: every <c>\r\n</c> and lone <c>\r</c> becomes <c>\n</c>.
///   This is the only difference between a CRLF-saved and an LF-saved copy of the same source.</item>
///   <item>Trim trailing whitespace (spaces and tabs) from the end of each individual line. Trailing
///   whitespace on a line is invisible and never significant in line-oriented code.</item>
///   <item>Trim leading and trailing blank lines / whitespace from the whole body, so a stray trailing
///   newline or a leading blank line does not change the hash.</item>
///   <item>UTF-8 encode the result (no BOM) and take its SHA-256.</item>
/// </list>
/// <para>The digest is returned as a lowercase, unseparated hex string. The transform is idempotent —
/// normalizing an already-normalized body is a no-op — so <see cref="Verify"/> is stable.</para>
///
/// <para><b>What is intentionally preserved.</b> Leading indentation, blank lines <em>between</em>
/// non-blank lines, internal spacing, casing, and comment text are all kept verbatim, because any of
/// them can carry meaning (Python block structure, here-doc/string contents, off-by-one edits) and we
/// would rather force an honest re-approval than silently accept a body we cannot prove is unchanged.</para>
///
/// <para><b>Keyless vs. keyed.</b> <see cref="ComputeContentHash"/>/<see cref="Verify"/> are a public,
/// deterministic content address that holds no secrets — they answer "is the body I have the body that was
/// approved?" but, being a bare SHA-256, a local <c>axon.db</c> tamperer could swap the code body AND
/// recompute the hash so the check still passes. <see cref="ComputeKeyedPin"/>/<see cref="VerifyKeyed"/>
/// close that gap (§12 layer 4): they HMAC-SHA256 the SAME canonical body under the application HMAC key
/// (the same DPAPI-protected key that seals the audit log and the spend ledger), so a stored pin is
/// tamper-EVIDENT — an attacker who rewrites the body cannot forge a matching pin without the key, and a
/// pin sealed on one machine will not verify under another machine's key. Both variants share the exact
/// same normalization, so they are immune to the same cosmetic CRLF/LF and trailing-whitespace differences.
/// The keyed pin carries a distinguishing <c>hmac:</c> prefix so it can never be confused with a keyless
/// hex digest. The type is immutable and safe to share across threads.</para>
/// </summary>
public sealed class TrustPin : ITrustPin
{
    /// <summary>
    /// Computes the trust-pin hash of a skill <paramref name="body"/>: the lowercase hex SHA-256 of the
    /// body's canonical UTF-8 form. Two bodies that differ only in line-ending style, trailing per-line
    /// whitespace, or leading/trailing blank lines produce the same hash; any change to an actual token
    /// produces a different hash. See the type remarks for the exact, ordered normalization.
    /// </summary>
    /// <param name="body">The skill code body to pin. Must not be null.</param>
    /// <returns>A 64-character lowercase hexadecimal SHA-256 digest of the normalized body.</returns>
    public string ComputeContentHash(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        string normalized = Normalize(body);
        byte[] utf8 = Encoding.UTF8.GetBytes(normalized);
        byte[] digest = SHA256.HashData(utf8);
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>
    /// Verifies that <paramref name="body"/> still hashes to the pinned <paramref name="storedHash"/>.
    ///
    /// <para>Returns <c>true</c> only if recomputing <see cref="ComputeContentHash"/> over
    /// <paramref name="body"/> yields a hash equal to <paramref name="storedHash"/> under an ordinal,
    /// case-insensitive comparison (so a pin stored in either hex case still matches). A <c>false</c>
    /// result means the body has changed since it was approved — the approved skill mutated — and it
    /// must not run until re-approved. A null or empty <paramref name="storedHash"/> can never match a
    /// real digest and so returns <c>false</c> (fail-closed); a null <paramref name="body"/> likewise
    /// returns <c>false</c> rather than throwing, so a verification call site cannot be made to crash by
    /// a missing body.</para>
    /// </summary>
    /// <param name="storedHash">The hash pinned at approval time (the value compared against).</param>
    /// <param name="body">The body about to be executed, which must match the pin.</param>
    /// <returns><c>true</c> iff the recomputed hash equals <paramref name="storedHash"/>.</returns>
    public bool Verify(string storedHash, string body)
    {
        // Fail-closed on missing inputs: no pin and/or no body can never be a verified match.
        if (string.IsNullOrEmpty(storedHash) || body is null)
            return false;

        string recomputed = ComputeContentHash(body);
        return string.Equals(recomputed, storedHash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Distinguishing prefix on every keyed pin so it can never be mistaken for a keyless hex digest.</summary>
    private const string KeyedPrefix = "hmac:";

    /// <summary>
    /// Computes the KEYED trust-pin of a skill <paramref name="body"/>: <c>"hmac:"</c> followed by the
    /// lowercase-hex <c>HMAC-SHA256</c>, under the application HMAC <paramref name="key"/>, of the body's
    /// canonical UTF-8 form (the SAME normalization <see cref="ComputeContentHash"/> uses). Two bodies that
    /// differ only in line-ending style, trailing per-line whitespace, or leading/trailing blank lines pin to
    /// the same value; any change to an actual token, or a different key, produces a different pin. Because
    /// the digest is keyed, a tamperer who swaps the stored body cannot recompute a matching pin without the
    /// key — the pin is tamper-evident, not merely a content address.
    /// </summary>
    /// <param name="body">The skill code body to pin. Must not be null.</param>
    /// <param name="key">The application HMAC key (the same DPAPI-protected key as the audit/spend layers).</param>
    /// <returns>A pin of the form <c>hmac:&lt;64-char lowercase hex&gt;</c>.</returns>
    public string ComputeKeyedPin(string body, ReadOnlySpan<byte> key)
    {
        ArgumentNullException.ThrowIfNull(body);

        string normalized = Normalize(body);
        byte[] utf8 = Encoding.UTF8.GetBytes(normalized);
        byte[] mac = HMACSHA256.HashData(key, utf8);
        return KeyedPrefix + Convert.ToHexString(mac).ToLowerInvariant();
    }

    /// <summary>
    /// Verifies that <paramref name="body"/> still produces the keyed <paramref name="storedPin"/> under
    /// <paramref name="key"/>.
    ///
    /// <para>Returns <c>true</c> only if recomputing <see cref="ComputeKeyedPin"/> over
    /// <paramref name="body"/> with <paramref name="key"/> yields a value byte-equal to
    /// <paramref name="storedPin"/> under a constant-time comparison (so the match position cannot leak via
    /// timing). A <c>false</c> result means the body changed since approval (tampered), the key is foreign
    /// (a pin sealed on another machine), or the stored value is missing / lacks the <c>hmac:</c> prefix —
    /// all of which fail closed: the skill must be re-approved rather than run. A null
    /// <paramref name="body"/> returns <c>false</c> rather than throwing, so a verification call site cannot
    /// be crashed by a missing body.</para>
    /// </summary>
    /// <param name="storedPin">The keyed pin sealed at approval time (the value compared against).</param>
    /// <param name="body">The body about to be executed, which must match the pin.</param>
    /// <param name="key">The application HMAC key used at approval time.</param>
    /// <returns><c>true</c> iff the recomputed keyed pin equals <paramref name="storedPin"/>.</returns>
    public bool VerifyKeyed(string storedPin, string body, ReadOnlySpan<byte> key)
    {
        // Fail-closed on missing inputs or a non-keyed value: only a real "hmac:"-prefixed pin can match.
        if (string.IsNullOrEmpty(storedPin) || body is null || !storedPin.StartsWith(KeyedPrefix, StringComparison.Ordinal))
            return false;

        string recomputed = ComputeKeyedPin(body, key);
        // Constant-time compare over the ASCII bytes (the pins are lowercase hex with a fixed ASCII prefix).
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(recomputed),
            Encoding.ASCII.GetBytes(storedPin));
    }

    /// <summary>
    /// Applies the canonicalization described in the type remarks: CRLF/CR → LF, trailing per-line
    /// whitespace stripped, leading/trailing blank lines and whitespace trimmed from the whole body.
    /// Idempotent. Internal structure (indentation, interior blank lines, casing, comments) is preserved.
    /// </summary>
    private static string Normalize(string body)
    {
        // 1. Line endings → "\n". Handle the three encodings (\r\n, lone \r, \n) without an intermediate
        //    "\n\n" artifact: replace \r\n first, then any remaining lone \r.
        string lf = body.Replace("\r\n", "\n").Replace('\r', '\n');

        // 2. Trim trailing whitespace from each line. We rebuild rather than regex so the transform is
        //    obvious and allocation-predictable. Splitting on '\n' (already the only line ending) keeps
        //    interior blank lines intact as empty entries, which join back identically.
        string[] lines = lf.Split('\n');
        for (int i = 0; i < lines.Length; i++)
            lines[i] = lines[i].TrimEnd(' ', '\t');

        string perLineTrimmed = string.Join('\n', lines);

        // 3. Trim leading/trailing whitespace (including the blank lines that step 2 produced at the
        //    head/tail and any trailing newline) from the whole body.
        return perLineTrimmed.Trim();
    }
}
