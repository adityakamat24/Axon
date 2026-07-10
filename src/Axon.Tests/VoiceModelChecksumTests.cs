using System.Security.Cryptography;
using System.Text;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the checksum-pinning seam added to the local voice-model downloaders (workstream W3): SHA-256
/// computation, the "is this a real pin or the unset placeholder" gate, and
/// <see cref="LocalSttService.VerifyChecksumAsync"/>'s three outcomes (placeholder-skip / match-pass /
/// mismatch-throws-and-deletes). Mirrors <c>Axon.FastPath.MiniLmModelInstaller</c>'s pattern. LocalTtsService
/// and KokoroTtsService both route through <see cref="LocalSttService.VerifyChecksumAsync"/> rather than
/// duplicating it (same assembly) — their own tests below only cover their allowlist/constant wiring.
/// Fully offline: no network, no real model downloads.
/// </summary>
public sealed class VoiceModelChecksumTests : IDisposable
{
    private readonly string _dir;

    public VoiceModelChecksumTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "axon-checksum-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string WriteTempFile(byte[] content)
    {
        string path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(path, content);
        return path;
    }

    /// <summary>Independent SHA-256 computation (not the code under test) so the test isn't tautological.</summary>
    private static string IndependentSha256Hex(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    // ── LooksLikePinnedHash — pure gate: real 64-hex-char pin vs. placeholder/garbage ──────────────

    [Theory]
    [InlineData("UNVERIFIED-PLACEHOLDER-FILL-BEFORE-SHIPPING")]
    [InlineData("")]
    [InlineData("abc123")]                                                              // far too short
    [InlineData("zz11111111111111111111111111111111111111111111111111111111111")]        // 65 chars, non-hex
    public void LooksLikePinnedHash_RejectsPlaceholderOrGarbage(string candidate)
    {
        Assert.False(LocalSttService.LooksLikePinnedHash(candidate));
    }

    [Fact]
    public void LooksLikePinnedHash_RejectsNull()
    {
        Assert.False(LocalSttService.LooksLikePinnedHash(null!));
    }

    [Fact]
    public void LooksLikePinnedHash_Accepts64HexChars_AnyCase()
    {
        Assert.True(LocalSttService.LooksLikePinnedHash(new string('a', 64)));
        Assert.True(LocalSttService.LooksLikePinnedHash("AbCd" + new string('1', 60)));
    }

    [Fact]
    public void LooksLikePinnedHash_RejectsOneBadCharacterAmong64()
    {
        string almostValid = new string('a', 63) + "g"; // 'g' is not a hex digit
        Assert.False(LocalSttService.LooksLikePinnedHash(almostValid));
    }

    // ── ComputeSha256Async ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ComputeSha256Async_MatchesIndependentComputation_AndIsLowercaseHex()
    {
        byte[] content = Encoding.UTF8.GetBytes("axon voice model checksum test payload");
        string path = WriteTempFile(content);
        string expected = IndependentSha256Hex(content);

        string actual = await LocalSttService.ComputeSha256Async(path, CancellationToken.None);

        Assert.Equal(expected, actual);
        Assert.Equal(64, actual.Length);
        Assert.Equal(actual, actual.ToLowerInvariant());
    }

    // ── VerifyChecksumAsync: placeholder-skip / match-pass / mismatch-throw+delete ──────────────────

    [Fact]
    public async Task VerifyChecksumAsync_PlaceholderHash_SkipsVerification_FileSurvives()
    {
        string path = WriteTempFile(new byte[] { 1, 2, 3 });

        // Must not throw even though the file's real hash doesn't match anything — placeholder means
        // "not verifiable yet", never "block a legitimate download".
        await LocalSttService.VerifyChecksumAsync(
            path, "UNVERIFIED-PLACEHOLDER-FILL-BEFORE-SHIPPING", "test asset", CancellationToken.None);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task VerifyChecksumAsync_EmptyHash_SkipsVerification_FileSurvives()
    {
        string path = WriteTempFile(new byte[] { 9, 9, 9 });
        await LocalSttService.VerifyChecksumAsync(path, "", "test asset", CancellationToken.None);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task VerifyChecksumAsync_MatchingHash_PassesSilently_FileSurvives()
    {
        byte[] content = Encoding.UTF8.GetBytes("a legitimate, untampered download");
        string path = WriteTempFile(content);
        string expected = IndependentSha256Hex(content);

        await LocalSttService.VerifyChecksumAsync(path, expected, "test asset", CancellationToken.None);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task VerifyChecksumAsync_MatchingHash_IsCaseInsensitive()
    {
        byte[] content = Encoding.UTF8.GetBytes("case insensitivity check");
        string path = WriteTempFile(content);
        string expectedUpper = IndependentSha256Hex(content).ToUpperInvariant();

        await LocalSttService.VerifyChecksumAsync(path, expectedUpper, "test asset", CancellationToken.None);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task VerifyChecksumAsync_Mismatch_ThrowsInvalidDataException_AndDeletesFile()
    {
        byte[] content = Encoding.UTF8.GetBytes("tampered or corrupted download");
        string path = WriteTempFile(content);
        string wrongHash = new string('f', 64); // guaranteed not this content's real hash

        InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LocalSttService.VerifyChecksumAsync(path, wrongHash, "test asset", CancellationToken.None));

        Assert.Contains("SHA-256 mismatch", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(path)); // deleted — never left around for the caller to extract
    }

    // ── LocalTtsService's per-model-name allowlist ──────────────────────────────────────────────────

    [Fact]
    public void LocalTtsService_DefaultModelName_IsInThePinnedAllowlist()
    {
        Assert.True(LocalTtsService.PinnedModelSha256.ContainsKey("vits-piper-en_US-amy-medium"));
    }

    [Fact]
    public void LocalTtsService_UserTypedNonDefaultModelName_HasNoPin()
    {
        // A free-text model name the user typed themselves has nothing to verify against — the download
        // path must skip verification (with a warning) instead of throwing/blocking.
        Assert.False(LocalTtsService.PinnedModelSha256.ContainsKey("vits-piper-en_US-lessac-medium"));
        Assert.False(LocalTtsService.PinnedModelSha256.ContainsKey("some-custom-model-i-typed"));
    }

    // ── Placeholder-state sanity ─────────────────────────────────────────────────────────────────────
    // These assertions are EXPECTED to start failing once someone fills in the real pinned hashes before
    // shipping — that's the intended signal, not a regression. Until then, all three downloaders must skip
    // verification (never block a legitimate download on an unset pin).

    [Fact]
    public void ProductionPins_AreStillPlaceholders_UntilFilledInBeforeShipping()
    {
        Assert.False(LocalSttService.LooksLikePinnedHash(LocalSttService.ModelArchiveSha256));
        Assert.False(LocalSttService.LooksLikePinnedHash(KokoroTtsService.ModelArchiveSha256));
        Assert.False(LocalSttService.LooksLikePinnedHash(LocalTtsService.PinnedModelSha256["vits-piper-en_US-amy-medium"]));
    }
}
