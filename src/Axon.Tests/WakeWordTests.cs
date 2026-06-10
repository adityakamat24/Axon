using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Offline coverage of the wake-word plane's PURE parts: <see cref="WakeSessionLogic.ShouldEndUtterance"/>
/// (the full threshold matrix — the session has no key release, so this predicate IS the UX) and
/// <see cref="WakeWordService.Pcm16ToFloat"/> (the engine feed conversion). The spotter inference itself is
/// live-verified (it needs the model files + a microphone).
/// </summary>
public sealed class WakeWordTests
{
    // ── ShouldEndUtterance: the wake session's self-release decision ──────────────

    [Fact]
    public void NaturalEnd_RequiresFinal_NoPendingInterim_AndQuietPastThreshold()
    {
        // Spoke + quiet past 1400ms ⇒ end.
        Assert.True(WakeSessionLogic.ShouldEndUtterance(
            anyFinal: true, interimPending: false, msSinceFinal: 1500, msSinceStart: 4000, everHeardSpeech: true));

        // Quiet but BELOW the inter-sentence endpointing window ⇒ keep listening (slow speakers pause ~1s).
        Assert.False(WakeSessionLogic.ShouldEndUtterance(true, false, 1000, 4000, true));

        // An interim newer than the last final = mid-sentence ⇒ never end, regardless of quiet.
        Assert.False(WakeSessionLogic.ShouldEndUtterance(true, true, 5000, 9000, true));
    }

    [Fact]
    public void FalseWake_DiesAfterGraceWindow_OnlyWhenTrulySilent()
    {
        // Never spoke, 8s elapsed ⇒ give up (quietly — the companion suppresses the feedback).
        Assert.True(WakeSessionLogic.ShouldEndUtterance(false, false, 0, 8000, everHeardSpeech: false));
        Assert.False(WakeSessionLogic.ShouldEndUtterance(false, false, 0, 7900, everHeardSpeech: false));

        // An interim arrived (user IS talking, just not finalized) ⇒ the no-speech timeout no longer applies.
        Assert.False(WakeSessionLogic.ShouldEndUtterance(false, true, 0, 12000, everHeardSpeech: true));
    }

    [Fact]
    public void FollowUpWindow_UsesItsShorterNoSpeechBudget()
    {
        // A silent follow-up window closes at 4s (not the wake fire's 8s)…
        Assert.True(WakeSessionLogic.ShouldEndUtterance(false, false, 0, 4000, false,
            noSpeechTimeoutMs: WakeSessionLogic.FollowUpNoSpeechMs));
        Assert.False(WakeSessionLogic.ShouldEndUtterance(false, false, 0, 3900, false,
            noSpeechTimeoutMs: WakeSessionLogic.FollowUpNoSpeechMs));
        // …while speech inside the window flips it to the normal natural-end path.
        Assert.False(WakeSessionLogic.ShouldEndUtterance(false, true, 0, 6000, true,
            noSpeechTimeoutMs: WakeSessionLogic.FollowUpNoSpeechMs));
        Assert.True(WakeSessionLogic.ShouldEndUtterance(true, false, 1500, 6000, true,
            noSpeechTimeoutMs: WakeSessionLogic.FollowUpNoSpeechMs));
    }

    [Fact]
    public void HardCap_AlwaysWins()
    {
        // Even mid-sentence at 30s, the session ends — a wake session never listens forever.
        Assert.True(WakeSessionLogic.ShouldEndUtterance(false, true, 0, 30000, true));
        Assert.True(WakeSessionLogic.ShouldEndUtterance(true, true, 100, 30001, true));
    }

    // ── Bug 1: ShouldEndLocalUtterance — energy endpointing for the LOCAL STT wake/follow-up path ──

    [Fact]
    public void LocalEndpoint_QuietAfterSpeech_Ends()
    {
        // Spoke, then ~1.2s of sustained silence ⇒ end (the live "3s utterance, 30s wait" bug is gone).
        Assert.True(WakeSessionLogic.ShouldEndLocalUtterance(
            speechDetected: true, msSinceSpeech: WakeSessionLogic.LocalEndQuietMs, msSinceStart: 5000));
        // Speech, but not yet quiet long enough ⇒ keep listening (a slow speaker's mid-sentence pause).
        Assert.False(WakeSessionLogic.ShouldEndLocalUtterance(
            speechDetected: true, msSinceSpeech: WakeSessionLogic.LocalEndQuietMs - 100, msSinceStart: 5000));
    }

    [Fact]
    public void LocalEndpoint_NeverSpoke_TimesOut()
    {
        // No speech at all within the no-speech grace ⇒ close (false wake / empty follow-up).
        Assert.True(WakeSessionLogic.ShouldEndLocalUtterance(
            speechDetected: false, msSinceSpeech: 0, msSinceStart: WakeSessionLogic.NoSpeechTimeoutMs));
        Assert.False(WakeSessionLogic.ShouldEndLocalUtterance(
            speechDetected: false, msSinceSpeech: 0, msSinceStart: WakeSessionLogic.NoSpeechTimeoutMs - 100));
        // Follow-up windows use the shorter 4s budget.
        Assert.True(WakeSessionLogic.ShouldEndLocalUtterance(
            speechDetected: false, msSinceSpeech: 0, msSinceStart: WakeSessionLogic.FollowUpNoSpeechMs,
            noSpeechTimeoutMs: WakeSessionLogic.FollowUpNoSpeechMs));
    }

    [Fact]
    public void LocalEndpoint_HardCap_IsFifteenSeconds_AndAlwaysWins()
    {
        Assert.Equal(15000, WakeSessionLogic.LocalHardCapMs);
        // Even while still hearing speech, the 15s local ceiling ends the session (halves the old 30s worst case).
        Assert.True(WakeSessionLogic.ShouldEndLocalUtterance(
            speechDetected: true, msSinceSpeech: 0, msSinceStart: WakeSessionLogic.LocalHardCapMs));
        // Just under the cap, still hearing speech ⇒ keep going.
        Assert.False(WakeSessionLogic.ShouldEndLocalUtterance(
            speechDetected: true, msSinceSpeech: 0, msSinceStart: WakeSessionLogic.LocalHardCapMs - 100));
    }

    [Fact]
    public void LocalEndpoint_SpeechFloor_IsAboveTheLoggedNoiseLevel()
    {
        // The live log shows silence at RMS ~0.000-0.001 and speech at 0.05-0.17; the floor must sit between.
        Assert.True(WakeSessionLogic.SpeechRmsFloor > 0.001f);
        Assert.True(WakeSessionLogic.SpeechRmsFloor < 0.05f);
    }

    // ── Pcm16ToFloat: the engine feed ─────────────────────────────────────────────

    [Fact]
    public void Pcm16ToFloat_ConvertsLittleEndianSignedToUnitRange()
    {
        // 0, +32767 (max), -32768 (min), -1 — little-endian byte pairs.
        byte[] pcm = { 0x00, 0x00, 0xFF, 0x7F, 0x00, 0x80, 0xFF, 0xFF };

        float[] f = WakeWordService.Pcm16ToFloat(pcm);

        Assert.Equal(4, f.Length);
        Assert.Equal(0f, f[0]);
        Assert.Equal(32767f / 32768f, f[1], 5);
        Assert.Equal(-1f, f[2], 5);
        Assert.Equal(-1f / 32768f, f[3], 6);
        Assert.All(f, s => Assert.InRange(s, -1f, 1f));
    }

    [Fact]
    public void Pcm16ToFloat_EmptyAndOddInput_AreSafe()
    {
        Assert.Empty(WakeWordService.Pcm16ToFloat(System.Array.Empty<byte>()));
        Assert.Single(WakeWordService.Pcm16ToFloat(new byte[] { 0x10, 0x00, 0x20 })); // trailing odd byte dropped
    }

    // ── ValidateKeywordsFile: the managed guard that keeps a bad file from native-aborting the process ──

    [Fact]
    public void ValidateKeywordsFile_AcceptsKnownTokens_RejectsCorruptOnes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-kw-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string tokens = Path.Combine(dir, "tokens.txt");
            File.WriteAllLines(tokens, new[] { "▁HE 1", "Y 2", "▁A 3", "X 4", "ON 5" });

            // Good file: tokens + annotations parse clean.
            string good = Path.Combine(dir, "good.txt");
            File.WriteAllText(good, "▁HE Y ▁A X ON :2.5 #0.12 @HEY_AXON\n▁A X ON :2.5 #0.15 @AXON\n");
            WakeWordService.ValidateKeywordsFile(good, tokens); // must not throw

            // Mis-encoded file (the '▁' mangled to '?' — the exact corruption that once killed the app).
            string bad = Path.Combine(dir, "bad.txt");
            File.WriteAllText(bad, "?HE Y ?A X ON :2.5 #0.12 @HEY_AXON\n");
            Assert.Throws<InvalidDataException>(() => WakeWordService.ValidateKeywordsFile(bad, tokens));

            // BOM-prefixed file: the first token reads as BOM+token — must be caught, not crash natively.
            string bom = Path.Combine(dir, "bom.txt");
            File.WriteAllBytes(bom, new byte[] { 0xEF, 0xBB, 0xBF }
                .Concat(System.Text.Encoding.UTF8.GetBytes("X ON @AX\n")).ToArray());
            WakeWordService.ValidateKeywordsFile(bom, tokens); // BOM is stripped → tokens known → fine
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

/// <summary>
/// The follow-up window's DIRECTEDNESS guards (<see cref="WakeSessionLogic.FollowUpSkipReason"/>): the mic
/// must not auto-reopen into music, into a song THIS turn just started (the SMTC race), or into a call where
/// the user's words belong to other people — the owner's "it answers the lyrics / thinks I'm talking to it
/// in a meeting" loops. The wake word stays the explicit way through.
/// </summary>
public sealed class FollowUpDirectednessTests
{
    [Fact]
    public void Opens_WhenNothingContendsForTheMic()
        => Assert.Null(WakeSessionLogic.FollowUpSkipReason(
            new[] { "web_search", "get_datetime" }, mediaPlaying: false, micInUseElsewhere: false));

    [Fact]
    public void Skips_WhileMediaPlays()
        => Assert.Contains("media", WakeSessionLogic.FollowUpSkipReason(
            Array.Empty<string>(), mediaPlaying: true, micInUseElsewhere: false));

    [Fact]
    public void Skips_WhenAnotherAppHoldsTheMic()
        => Assert.Contains("microphone", WakeSessionLogic.FollowUpSkipReason(
            Array.Empty<string>(), mediaPlaying: false, micInUseElsewhere: true));

    [Theory]
    [InlineData("spotify_play")]
    [InlineData("spotify_resume")]
    [InlineData("spotify_next")]
    [InlineData("spotify_previous")]
    public void Skips_WhenThisTurnStartedPlayback_EvenBeforeSmtcReportsIt(string tool)
        => Assert.Contains(tool, WakeSessionLogic.FollowUpSkipReason(
            new[] { "list_files", tool }, mediaPlaying: false, micInUseElsewhere: false));

    [Theory]
    [InlineData("spotify_pause")]       // pausing music makes the room QUIETER — follow-up is fine
    [InlineData("spotify_set_volume")]
    [InlineData("spotify_now_playing")]
    [InlineData("launch_app")]          // opening an app is not starting audio
    public void Opens_ForNonPlaybackTools(string tool)
        => Assert.Null(WakeSessionLogic.FollowUpSkipReason(
            new[] { tool }, mediaPlaying: false, micInUseElsewhere: false));

    [Fact]
    public void MicProbe_NeverThrows_AndReturnsABool()
    {
        // Smoke: the WASAPI session enumeration must never take the voice loop down, whatever the audio
        // stack is doing on this machine. (Result depends on the environment — only the contract is pinned.)
        bool _ = Axon.Perception.MicrophoneUsage.IsAnotherAppCapturing();
    }
}
