using Axon;
using Axon.Core;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Phase 2.3 — Voice-provider plan resolution tests.
///
/// These tests exercise the PURE decision logic that determines which STT and TTS chain
/// Axon will use based on settings and model/key installation state.  No network, no audio
/// hardware, no API spend.
///
/// Sections:
///   1. STT provider selection (UseLocalSttForSession logic mirrored as a pure helper)
///   2. TTS chain order (ElevenLabs → Kokoro → Piper → silent)
///   3. ArmLocalTtsPrimary demotes ElevenLabs via backoff
///   4. No-key, no-model messaging guard (CompanionManager feedback text)
///   5. Real Kokoro synthesis smoke test (only runs when model is installed on the machine)
/// </summary>
public sealed class VoiceProviderPlanTests
{
    // ─────────────────────────────────────────────────────────────────────────────
    // 1. STT provider selection (pure helper mirrors CompanionManager.UseLocalSttForSession)
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Mirrors the logic in CompanionManager.UseLocalSttForSession() as a pure function
    /// so the decision table can be exhaustively unit-tested without creating a full
    /// CompanionManager (which needs audio hardware / WPF dispatcher).
    /// </summary>
    private static bool ResolveUseLocalStt(
        string sttProvider,
        bool localSttServiceNonNull,
        bool modelInstalledOnDisk)
    {
        if (!string.Equals(sttProvider, "local", StringComparison.OrdinalIgnoreCase))
            return false;
        return localSttServiceNonNull || modelInstalledOnDisk;
    }

    [Theory]
    [InlineData("local",      true,  true,  true)]   // local selected, service wired, model on disk → local
    [InlineData("local",      true,  false, true)]   // local selected, service wired, model absent  → local (service already wired means model installed at wire-time)
    [InlineData("local",      false, true,  true)]   // local selected, service null, model on disk   → local (will be created by press path)
    [InlineData("local",      false, false, false)]  // local selected, neither → false (triggers download / AssemblyAI fallback)
    [InlineData("assemblyai", true,  true,  false)]  // explicit assemblyai → never use local
    [InlineData("assemblyai", false, false, false)]  // explicit assemblyai, nothing installed → false
    [InlineData("",           true,  true,  false)]  // empty provider (unset) → false (falls to AssemblyAI path)
    [InlineData("LOCAL",      true,  true,  true)]   // case-insensitive: "LOCAL" still resolves local
    [InlineData("Local",      false, true,  true)]   // case-insensitive: "Local" still resolves local
    public void ResolveUseLocalStt_MatchesExpectedDecision(
        string sttProvider,
        bool serviceNonNull,
        bool modelInstalled,
        bool expected)
    {
        bool actual = ResolveUseLocalStt(sttProvider, serviceNonNull, modelInstalled);
        Assert.Equal(expected, actual);
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // 2. TTS chain: pure helper mirrors SpeakWithLocalBackupAsync routing decision
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Which voice will be the primary TTS for this turn?
    /// Mirrors the real chain: ElevenLabs (if key present and not backed-off) →
    /// local-primary-armed (if ArmLocalTtsPrimary called) → local fallback.
    /// </summary>
    public enum TtsTier { ElevenLabs, LocalPrimary, Silent }

    private static TtsTier ResolveTtsTier(
        bool hasElevenLabsKey,
        bool localTtsPrimaryArmed,   // ArmLocalTtsPrimary called (backoff set to far future)
        bool hasLocalTts)
    {
        if (hasElevenLabsKey && !localTtsPrimaryArmed)
            return TtsTier.ElevenLabs;
        if (hasLocalTts)
            return TtsTier.LocalPrimary;
        return TtsTier.Silent;
    }

    [Theory]
    [InlineData(true,  false, true,  TtsTier.ElevenLabs)]    // has key + local backup  → ElevenLabs leads
    [InlineData(true,  false, false, TtsTier.ElevenLabs)]    // has key, no local        → ElevenLabs (no fallback available)
    [InlineData(false, false, true,  TtsTier.LocalPrimary)]  // no key, local installed  → local primary
    [InlineData(false, false, false, TtsTier.Silent)]        // no key, no local         → silent
    [InlineData(true,  true,  true,  TtsTier.LocalPrimary)]  // armed (quota) + local    → local primary
    [InlineData(true,  true,  false, TtsTier.Silent)]        // armed (quota), no local  → silent
    public void ResolveTtsTier_MatchesExpectedChain(
        bool hasElevenLabsKey,
        bool localTtsPrimaryArmed,
        bool hasLocalTts,
        TtsTier expected)
    {
        var actual = ResolveTtsTier(hasElevenLabsKey, localTtsPrimaryArmed, hasLocalTts);
        Assert.Equal(expected, actual);
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // 3. AppSettings defaults
    // ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AppSettings_DefaultSttProvider_IsWindows()
    {
        // W3 (lightweight default): Windows built-in speech is the free, no-download STT default;
        // Parakeet ("local") and AssemblyAI are explicit opt-ins.
        var s = new AppSettings();
        Assert.Equal("windows", s.SttProvider);
    }

    [Fact]
    public void AppSettings_DefaultLocalVoice_IsAuto()
    {
        var s = new AppSettings();
        Assert.Equal("auto", s.LocalVoice);
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // 3b. LocalVoicePlan — auto-pick decision (Kokoro vs Piper by measured RTF)
    // ─────────────────────────────────────────────────────────────────────────────

    [Theory]
    // Explicit forces ignore install/RTF entirely.
    [InlineData("kokoro", false, 0.0,  LocalVoiceEngine.Kokoro)]  // forced Kokoro even if "not installed" flag
    [InlineData("kokoro", true,  0.5,  LocalVoiceEngine.Kokoro)]  // forced Kokoro even at slow RTF
    [InlineData("piper",  true,  9.9,  LocalVoiceEngine.Piper)]   // forced Piper even if Kokoro is fast
    [InlineData("Piper",  true,  9.9,  LocalVoiceEngine.Piper)]   // case-insensitive force
    // Auto: Kokoro only when installed AND fast enough (>= 1.3).
    [InlineData("auto",   true,  4.0,  LocalVoiceEngine.Kokoro)]  // fast Kokoro → Kokoro
    [InlineData("auto",   true,  1.3,  LocalVoiceEngine.Kokoro)]  // exactly at the threshold → Kokoro
    [InlineData("auto",   true,  1.29, LocalVoiceEngine.Piper)]   // just below threshold → Piper
    [InlineData("auto",   true,  0.70, LocalVoiceEngine.Piper)]   // the live RTF (~0.7) → Piper
    [InlineData("auto",   false, 9.9,  LocalVoiceEngine.Piper)]   // Kokoro not installed → Piper
    [InlineData("auto",   true,  0.0,  LocalVoiceEngine.Piper)]   // not probed yet (0) → Piper (fail-safe)
    [InlineData("AUTO",   true,  4.0,  LocalVoiceEngine.Kokoro)]  // case-insensitive auto
    // Unknown value falls back to the auto rule (fail-safe), not a crash.
    [InlineData("",       true,  4.0,  LocalVoiceEngine.Kokoro)]
    [InlineData("weird",  true,  0.5,  LocalVoiceEngine.Piper)]
    public void LocalVoicePlan_Resolve_MatchesDecisionTable(
        string localVoice, bool kokoroInstalled, double rtf, LocalVoiceEngine expected)
    {
        Assert.Equal(expected, LocalVoicePlan.Resolve(localVoice, kokoroInstalled, rtf));
    }

    [Fact]
    public void LocalVoicePlan_IsAuto_IsExplicit_Helpers()
    {
        Assert.True(LocalVoicePlan.IsAuto("auto"));
        Assert.True(LocalVoicePlan.IsAuto("AUTO"));
        Assert.False(LocalVoicePlan.IsAuto("kokoro"));
        Assert.True(LocalVoicePlan.IsExplicitKokoro("Kokoro"));
        Assert.False(LocalVoicePlan.IsExplicitKokoro("auto"));
        Assert.True(LocalVoicePlan.IsExplicitPiper("piper"));
        Assert.False(LocalVoicePlan.IsExplicitPiper("auto"));
    }

    [Fact]
    public void LocalVoicePlan_TooSlowLogLine_HasExpectedFormat()
    {
        string line = LocalVoicePlan.TooSlowLogLine(0.70);
        Assert.Contains("Kokoro RTF 0.70 too slow for streaming", line);
        Assert.Contains("using Piper for instant replies", line);
        Assert.Contains("override in Settings", line);
        Assert.StartsWith("[TTS-local]", line);
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // 4. LocalVoice routing — AppSettings.LocalVoice selects Kokoro vs Piper
    // ─────────────────────────────────────────────────────────────────────────────

    private static bool ResolveLocalVoiceIsKokoro(string localVoice) =>
        string.Equals(localVoice, "kokoro", StringComparison.OrdinalIgnoreCase);

    [Theory]
    [InlineData("kokoro", true)]
    [InlineData("Kokoro", true)]
    [InlineData("KOKORO", true)]
    [InlineData("piper",  false)]
    [InlineData("Piper",  false)]
    [InlineData("",       false)]
    public void ResolveLocalVoice_CaseInsensitive(string localVoice, bool expectedKokoro)
    {
        Assert.Equal(expectedKokoro, ResolveLocalVoiceIsKokoro(localVoice));
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // 5. LocalSttService — StartUtterance / AcceptAudio / CancelUtterance smoke test
    //    (no model required — these code paths don't touch the model)
    // ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void LocalSttService_StartAndCancel_DoesNotThrow()
    {
        var svc = new LocalSttService();
        svc.StartUtterance();
        // Feed some fake audio (not enough for a real decode, but exercises the buffer path).
        svc.AcceptAudio(new byte[512], 512);
        svc.CancelUtterance();
        svc.Dispose();
    }

    [Fact]
    public void LocalSttService_CancelWithoutStart_DoesNotThrow()
    {
        var svc = new LocalSttService();
        svc.CancelUtterance(); // safe no-op
        svc.Dispose();
    }

    [Fact]
    public async Task LocalSttService_FinishWithoutStart_ReturnsEmpty()
    {
        var svc = new LocalSttService();
        var result = await svc.FinishUtteranceAsync();
        Assert.True(string.IsNullOrEmpty(result.Transcript));
        svc.Dispose();
    }

    [Fact]
    public async Task LocalSttService_FinishBelowMinFloor_ReturnsEmptyWithoutDecoding()
    {
        // 50ms of audio (< 200ms floor) — should return empty without attempting to load the model.
        const int bytesFor50ms = 16_000 * 2 / 20; // 1600 bytes
        var svc = new LocalSttService();
        svc.StartUtterance();
        svc.AcceptAudio(new byte[bytesFor50ms], bytesFor50ms);
        // This must return empty quickly — if it tried to load the model it would be slow / throw
        // ModelNotInstalledException when the model is absent.
        var result = await svc.FinishUtteranceAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(string.IsNullOrEmpty(result.Transcript));
        svc.Dispose();
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // 6. KokoroTtsService — pure helpers
    // ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void KokoroTtsService_GetModelDir_ContainsExpectedModelName()
    {
        string dir = KokoroTtsService.GetModelDir();
        Assert.Contains("kokoro-int8-en-v0_19", dir, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void KokoroTtsService_FloatToPcm16_ClampedCorrectly()
    {
        float[] input  = { 0f, 1f, -1f, 1.5f, -1.5f };
        byte[] pcm = KokoroTtsService.FloatToPcm16(input);
        Assert.Equal(input.Length * 2, pcm.Length);

        // 0 → { 0x00, 0x00 }
        short s0 = (short)(pcm[0] | (pcm[1] << 8));
        Assert.Equal(0, s0);

        // 1.0f → 32767
        short sMax = (short)(pcm[2] | (pcm[3] << 8));
        Assert.Equal(32767, sMax);

        // -1.0f → -32767
        short sMin = (short)(pcm[4] | (pcm[5] << 8));
        Assert.Equal(-32767, sMin);

        // 1.5f clamped → 32767
        short sClamped = (short)(pcm[6] | (pcm[7] << 8));
        Assert.Equal(32767, sClamped);

        // -1.5f clamped → -32768
        short sNegClamped = (short)(pcm[8] | (pcm[9] << 8));
        Assert.Equal(short.MinValue, sNegClamped);
    }

    [Theory]
    [InlineData("Hello world.", new[] { "Hello world." })]         // short — single chunk, no terminal punct at 12+
    [InlineData("This is a test. Another sentence here.",
        new[] { "This is a test.", "Another sentence here." })]     // split on ". " at 14 chars
    [InlineData("Really? Yes! Go.",
        new[] { "Really? Yes!", "Go." })]                          // split at "!" (12 chars accumulated), flush "Go."
    public void KokoroTtsService_SplitSentences_ReturnsExpectedChunks(string input, string[] expected)
    {
        var result = KokoroTtsService.SplitSentences(input);
        Assert.Equal(expected.Length, result.Count);
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], result[i]);
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // 7. Real Kokoro synthesis smoke test
    //    Skipped when the model is not installed — guards against CI machines that
    //    do not have the 99 MB model bundle. On the developer machine (where the model
    //    IS present) this test must PASS and prove >0.4s of synthesized audio.
    // ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task KokoroTtsService_RealSynthesis_ProducesAudibleAudioWithoutPlaying()
    {
        string modelDir = KokoroTtsService.GetModelDir();
        if (!KokoroTtsService.IsModelInstalled(modelDir))
        {
            // Model not present on this machine — skip gracefully (CI / first-run environment).
            return;
        }

        // Build a minimal AppSettings with default Kokoro settings (speed 1.0, speaker 3).
        var settings = new AppSettings { KokoroSpeed = 1.0, KokoroSpeakerId = 0 };
        var svc = new KokoroTtsService(settings);

        // Synthesize without playing audio: use GenerateWithCallback (internal test path).
        // We collect all generated samples into a flat list to measure duration and RTF.
        var allSamples = new System.Collections.Generic.List<float>();
        int sampleRate = 0;

        // Use the internal BuildConfig + sherpa-onnx directly to avoid audio playback.
        int numThreads = Math.Max(1, Environment.ProcessorCount / 2);
        var config = KokoroTtsService.BuildConfig(modelDir, numThreads);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var engine = new SherpaOnnx.OfflineTts(config);
        sampleRate = engine.SampleRate;

        SherpaOnnx.OfflineTtsCallback collectSamples = (IntPtr ptr, int n) =>
        {
            var arr = new float[n];
            System.Runtime.InteropServices.Marshal.Copy(ptr, arr, 0, n);
            allSamples.AddRange(arr);
            return 1; // continue
        };

        const string testPhrase = "Axon is ready.";
        engine.GenerateWithCallback(testPhrase, 1.0f, 3, collectSamples);
        sw.Stop();

        engine.Dispose();
        svc.Dispose();

        // Assertions
        Assert.True(allSamples.Count > 0, "No samples generated — Kokoro synthesis returned empty output");

        double durationSeconds = (double)allSamples.Count / sampleRate;
        double rtf = sw.Elapsed.TotalSeconds / durationSeconds;

        // "Axon is ready." at normal speed should produce at least 0.4 seconds of audio.
        Assert.True(durationSeconds >= 0.4,
            $"Expected >= 0.4s of synthesized audio, got {durationSeconds:F3}s ({allSamples.Count} samples at {sampleRate} Hz)");

        // Log RTF for visibility (do not assert it — first load includes model warmup time
        // which inflates wall-clock time on machines where the model was just installed).
        await Task.Yield();
        Logger.Log($"[TEST] Kokoro real synthesis: {durationSeconds:F3}s audio, RTF={rtf:F3}, {allSamples.Count} samples at {sampleRate}Hz");
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // 7b. LocalVoicePlan.Resolve with a cached RTF below threshold → Piper (documents
    //     the skip-probe contract: no KokoroTtsService construction needed).
    // ─────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0.70, LocalVoiceEngine.Piper)]    // the live observed RTF: cached → Piper, no probe needed
    [InlineData(1.29, LocalVoiceEngine.Piper)]    // just below threshold
    [InlineData(1.30, LocalVoiceEngine.Kokoro)]   // at exact threshold → Kokoro (same as fresh probe)
    [InlineData(2.50, LocalVoiceEngine.Kokoro)]   // well above threshold
    public void LocalVoicePlan_Resolve_WithCachedRtf_SkipsProbeContract(
        double cachedRtf, LocalVoiceEngine expected)
    {
        // This documents that LocalVoicePlan.Resolve is the SAME function used when the cached RTF is
        // available — the App just calls it immediately without constructing KokoroTtsService first.
        // If Piper wins, no KokoroTtsService is ever built (the probe is truly skipped).
        var result = LocalVoicePlan.Resolve("auto", kokoroInstalled: true, kokoroMeasuredRtf: cachedRtf);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void LocalVoicePlan_Resolve_CachedRtfZero_YieldsPiper()
    {
        // 0 = "never measured" → Piper (same as no cached value, consistent fail-safe).
        Assert.Equal(LocalVoiceEngine.Piper,
            LocalVoicePlan.Resolve("auto", kokoroInstalled: true, kokoroMeasuredRtf: 0.0));
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // 7c. CompanionManager.ShouldUnload — pure idle-decision helper (Task 2)
    // ─────────────────────────────────────────────────────────────────────────────

    [Theory]
    // feature disabled (0 minutes = never unload)
    [InlineData(0,  21, true,  false)]   // feature off → never unload regardless of idle time
    [InlineData(0,  0,  true,  false)]   // feature off, 0 min elapsed
    // non-idle state blocks unload
    [InlineData(20, 21, false, false)]   // over threshold but not idle state
    [InlineData(20, 60, false, false)]   // far over threshold but not idle state
    // idle state + over threshold → unload
    [InlineData(20, 20, true,  true)]    // exactly at threshold
    [InlineData(20, 21, true,  true)]    // one minute over
    [InlineData(20, 60, true,  true)]    // well over
    // idle state + under threshold → do not unload
    [InlineData(20, 19, true,  false)]   // one minute under
    [InlineData(20, 0,  true,  false)]   // just used
    public void CompanionManager_ShouldUnload_PureDecision(
        int idleMinutes, int elapsedMinutes, bool isIdleState, bool expected)
    {
        var now = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);
        var lastUse = now.AddMinutes(-elapsedMinutes);
        bool result = CompanionManager.ShouldUnload(lastUse, now, idleMinutes, isIdleState);
        Assert.Equal(expected, result);
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // 8. Real local STT decode smoke test
    //    Skipped when the model is not installed. When the model IS present, this
    //    feeds 1s of silence and asserts the decode completes without crashing
    //    (silence decodes to an empty transcript — no exception is the pass condition).
    // ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task LocalSttService_RealDecode_SilenceDecodesCleanly()
    {
        // Use a temp override to avoid clobbering the real model dir.
        // If the model is NOT installed at the real path, skip this test.
        if (!LocalSttService.IsModelInstalled)
        {
            return; // skip: model not present
        }

        var svc = new LocalSttService();
        try
        {
            // 1 second of 16kHz mono PCM16 silence (32000 bytes, all zeros).
            const int bytesFor1s = 16_000 * 2;
            svc.StartUtterance();
            svc.AcceptAudio(new byte[bytesFor1s], bytesFor1s);

            // The decode must complete within a generous 30s timeout (typical: < 1s on a modern CPU).
            var result = await svc.FinishUtteranceAsync().WaitAsync(TimeSpan.FromSeconds(30));

            // Silence should produce an empty or near-empty transcript (not an exception).
            // We just assert it's not null (LocalSttResult always has a non-null Transcript).
            Assert.NotNull(result.Transcript);
            Assert.True(result.DurationMs >= 1000, $"Expected >= 1000ms audio duration, got {result.DurationMs}ms");

            Logger.Log($"[TEST] LocalSttService real decode: \"{result.Transcript}\", duration={result.DurationMs}ms, decodeMs={result.DecodeMs}ms");
        }
        finally
        {
            svc.Dispose();
        }
    }
}
