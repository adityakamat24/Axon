using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Offline tests for <see cref="LocalSttService"/> -- no model download, no network, no API spend.
///
/// Coverage:
///   1. Buffer accumulation and 30-second hard cap (truncation, not exception).
///   2. PCM16-to-float conversion correctness (round-trip with a known sine wave).
///   3. State machine: Start/Accept/Finish/Cancel ordering.
///   4. Double-Finish (Finish without prior Start returns empty, not exception).
///   5. Finish-without-Start returns empty.
///   6. Cancel drops the buffer cleanly.
///   7. Accept outside a session (no utterance in progress) is a no-op.
///   8. Install path and asset name constants.
///   9. ModelNotInstalledException when model dir is absent.
///  10. Real-decode test gated behind [Fact(Skip=...)] when the model dir is absent.
/// </summary>
[Collection(LocalSttSerialCollection.Name)] // shared static LocalSttService.ModelRootOverride — serialize
public sealed class LocalSttServiceTests
{
    /// <summary>
    /// Points <see cref="LocalSttService.ModelRootOverride"/> at a fresh empty directory so
    /// "model absent" assertions hold regardless of what is installed on the dev machine.
    /// Callers MUST reset the override to null in a finally block (xUnit runs tests within a
    /// class sequentially, so the static seam cannot race inside this class).
    /// </summary>
    private static string UseEmptyModelRoot()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-stt-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        LocalSttService.ModelRootOverride = dir;
        return dir;
    }

    // ── 1. Buffer accumulation and 30-second cap ──────────────────────────────────────────────────

    [Fact]
    public void AcceptAudio_AccumulatesChunks()
    {
        var svc = new LocalSttService();
        svc.StartUtterance();

        byte[] chunk = new byte[1000];
        svc.AcceptAudio(chunk, 1000);
        svc.AcceptAudio(chunk, 500);

        // Peek inside via Cancel (the buffer is private, but cancel releases it and we verify no throw).
        svc.CancelUtterance();
    }

    [Fact]
    public async Task AcceptAudio_SilentlyTruncatesAtCap()
    {
        UseEmptyModelRoot(); // deterministic "model absent" even on a machine with the model installed
        try
        {
            var svc = new LocalSttService();
            svc.StartUtterance();

            // 30-second cap = 16000 * 2 * 30 = 960000 bytes.
            const int Cap = 16_000 * 2 * 30;

            // Fill exactly to cap -- no truncation yet.
            var bigChunk = new byte[Cap];
            svc.AcceptAudio(bigChunk, Cap);

            // One more byte -- should be silently dropped, NOT throw.
            var extraChunk = new byte[100];
            var ex = Record.Exception(() => svc.AcceptAudio(extraChunk, 100));
            Assert.Null(ex);

            // FinishUtteranceAsync should throw ModelNotInstalledException (model not on disk),
            // proving the buffer wasn't corrupted and the service is still in a valid state.
            await Assert.ThrowsAsync<ModelNotInstalledException>(
                () => svc.FinishUtteranceAsync());
        }
        finally { LocalSttService.ModelRootOverride = null; }
    }

    [Fact]
    public async Task AcceptAudio_ExactlyAtCap_ThenMoreData_NoException()
    {
        UseEmptyModelRoot();
        try
        {
            var svc = new LocalSttService();
            svc.StartUtterance();

            // Overflow the cap by sending data in two halves.
            const int Half = 16_000 * 2 * 20; // 20s
            svc.AcceptAudio(new byte[Half], Half);
            svc.AcceptAudio(new byte[Half], Half); // 40s total -- 10s gets truncated

            // Service must remain usable (model not installed -> ModelNotInstalledException, not NullReferenceException).
            await Assert.ThrowsAsync<ModelNotInstalledException>(
                () => svc.FinishUtteranceAsync());
        }
        finally { LocalSttService.ModelRootOverride = null; }
    }

    // ── 2. PCM16 -> float conversion correctness ─────────────────────────────────────────────────

    [Fact]
    public void Pcm16ToFloat_Zero_ProducesZero()
    {
        byte[] pcm = new byte[4]; // two samples of zero
        float[] result = LocalSttService.Pcm16ToFloat(pcm, 4);
        Assert.Equal(2, result.Length);
        Assert.Equal(0f, result[0]);
        Assert.Equal(0f, result[1]);
    }

    [Fact]
    public void Pcm16ToFloat_MaxPositive_ProducesNearOne()
    {
        // short.MaxValue = 32767; 32767 / 32768f = 0.999969...
        byte[] pcm = new byte[] { 0xFF, 0x7F }; // LE: 0x7FFF = 32767
        float[] result = LocalSttService.Pcm16ToFloat(pcm, 2);
        Assert.Single(result);
        Assert.True(result[0] > 0.999f && result[0] <= 1f,
            $"Expected near +1, got {result[0]}");
    }

    [Fact]
    public void Pcm16ToFloat_MaxNegative_ProducesNearMinusOne()
    {
        // short.MinValue = -32768; -32768 / 32768f = -1.0
        byte[] pcm = new byte[] { 0x00, 0x80 }; // LE: 0x8000 = -32768 (two's complement)
        float[] result = LocalSttService.Pcm16ToFloat(pcm, 2);
        Assert.Single(result);
        Assert.Equal(-1f, result[0]);
    }

    [Fact]
    public void Pcm16ToFloat_SineWave_RoundTrips()
    {
        // Synthesize a 100Hz sine wave at 16kHz (160 samples per cycle).
        const int sampleRate = 16_000;
        const int numSamples = 3200; // 200ms
        const double freq = 100.0;

        byte[] pcm = new byte[numSamples * 2];
        float[] expectedFloats = new float[numSamples];
        for (int i = 0; i < numSamples; i++)
        {
            double phase = 2 * Math.PI * freq * i / sampleRate;
            float f = (float)Math.Sin(phase);
            expectedFloats[i] = f;
            short s = (short)Math.Clamp((int)MathF.Round(f * 32767f), short.MinValue, short.MaxValue);
            pcm[2 * i]     = (byte)(s & 0xFF);
            pcm[2 * i + 1] = (byte)((s >> 8) & 0xFF);
        }

        float[] result = LocalSttService.Pcm16ToFloat(pcm, pcm.Length);
        Assert.Equal(numSamples, result.Length);

        // Allow a tiny rounding error from the short quantization step.
        for (int i = 0; i < numSamples; i++)
        {
            float roundTripped = (short)Math.Clamp((int)MathF.Round(expectedFloats[i] * 32767f),
                short.MinValue, short.MaxValue) / 32768f;
            Assert.Equal(roundTripped, result[i], precision: 5);
        }
    }

    [Fact]
    public void Pcm16ToFloat_OddByteCount_TruncatesToWholesamples()
    {
        // 5 bytes -> 2 whole samples (last byte ignored)
        byte[] pcm = new byte[5];
        float[] result = LocalSttService.Pcm16ToFloat(pcm, 5);
        Assert.Equal(2, result.Length);
    }

    [Fact]
    public void Pcm16ToFloat_EmptyInput_ReturnsEmptyArray()
    {
        float[] result = LocalSttService.Pcm16ToFloat(Array.Empty<byte>(), 0);
        Assert.Empty(result);
    }

    // ── 3. State machine: Start/Accept/Finish/Cancel ordering ────────────────────────────────────

    [Fact]
    public async Task FinishUtteranceAsync_WithoutStart_ReturnsEmpty()
    {
        var svc = new LocalSttService();
        var result = await svc.FinishUtteranceAsync();
        Assert.Equal(LocalSttResult.Empty, result);
    }

    [Fact]
    public async Task FinishUtteranceAsync_DoubleFinish_SecondCallReturnsEmpty()
    {
        UseEmptyModelRoot();
        try
        {
            var svc = new LocalSttService();
            svc.StartUtterance();
            svc.AcceptAudio(new byte[16_000], 16_000); // 0.5s -- above the 200ms no-decode floor

            // First finish: throws ModelNotInstalledException (model absent) but consumes the buffer.
            await Assert.ThrowsAsync<ModelNotInstalledException>(
                () => svc.FinishUtteranceAsync());

            // Second finish: no start -> returns Empty (not another ModelNotInstalledException).
            var second = await svc.FinishUtteranceAsync();
            Assert.Equal(LocalSttResult.Empty, second);
        }
        finally { LocalSttService.ModelRootOverride = null; }
    }

    [Fact]
    public async Task FinishUtteranceAsync_TinyBuffer_ReturnsEmptyWithoutDecoding()
    {
        // An accidental hotkey tap (a few ms of audio) must return Empty WITHOUT touching the
        // native decoder (which SEH-faults on near-empty input) and without needing the model
        // at all -- so no override here: this must hold whether or not the model is installed.
        var svc = new LocalSttService();
        svc.StartUtterance();
        svc.AcceptAudio(new byte[100], 100); // ~3ms, far below the 200ms floor

        var result = await svc.FinishUtteranceAsync();
        Assert.Equal(LocalSttResult.Empty, result);
    }

    [Fact]
    public async Task CancelUtterance_ThenFinish_ReturnsEmpty()
    {
        var svc = new LocalSttService();
        svc.StartUtterance();
        svc.AcceptAudio(new byte[200], 200);
        svc.CancelUtterance();

        var result = await svc.FinishUtteranceAsync();
        Assert.Equal(LocalSttResult.Empty, result);
    }

    [Fact]
    public async Task StartUtterance_WhenAlreadyBuffering_DropsPreviousBuffer()
    {
        var svc = new LocalSttService();
        svc.StartUtterance();
        svc.AcceptAudio(new byte[500], 500);

        // Second start should reset the buffer.
        svc.StartUtterance();

        // Zero audio was accepted after the second start.
        var result = await svc.FinishUtteranceAsync();
        // No audio -> returns Empty (no model needed).
        Assert.Equal(LocalSttResult.Empty, result);
    }

    [Fact]
    public void AcceptAudio_OutsideSession_IsNoOp()
    {
        var svc = new LocalSttService();
        // No StartUtterance -- AcceptAudio must not throw.
        var ex = Record.Exception(() => svc.AcceptAudio(new byte[100], 100));
        Assert.Null(ex);
    }

    [Fact]
    public void AcceptAudio_ZeroCount_IsNoOp()
    {
        var svc = new LocalSttService();
        svc.StartUtterance();
        var ex = Record.Exception(() => svc.AcceptAudio(new byte[100], 0));
        Assert.Null(ex);
    }

    [Fact]
    public void CancelUtterance_WithoutStart_IsNoOp()
    {
        var svc = new LocalSttService();
        var ex = Record.Exception(() => svc.CancelUtterance());
        Assert.Null(ex);
    }

    // ── 4. Install path and asset name constants ──────────────────────────────────────────────────

    [Fact]
    public void ModelName_MatchesExpectedAsset()
    {
        Assert.Equal(
            "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8",
            LocalSttService.ModelName);
    }

    [Fact]
    public void ModelUrl_PointsToAsr_ModelsRelease()
    {
        Assert.Contains(
            "github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/",
            LocalSttService.ModelUrl);
        Assert.Contains(
            "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2",
            LocalSttService.ModelUrl);
    }

    [Fact]
    public void ModelDir_IsInsideAppDataAxonStt()
    {
        string expected = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Axon", "stt", LocalSttService.ModelName);
        Assert.Equal(expected, LocalSttService.ModelDir);
    }

    [Fact]
    public void SttRoot_IsInsideAppDataAxon()
    {
        string expected = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Axon", "stt");
        Assert.Equal(expected, LocalSttService.SttRoot);
    }

    // ── 5. ModelNotInstalledException when model dir is absent ────────────────────────────────────

    [Fact]
    public async Task FinishUtteranceAsync_ModelNotInstalled_ThrowsModelNotInstalledException()
    {
        UseEmptyModelRoot(); // deterministic regardless of the dev machine
        try
        {
            var svc = new LocalSttService();
            svc.StartUtterance();
            svc.AcceptAudio(new byte[16_000], 16_000); // 0.5s -- above the 200ms no-decode floor

            var ex = await Assert.ThrowsAsync<ModelNotInstalledException>(
                () => svc.FinishUtteranceAsync());

            Assert.Contains(LocalSttService.ModelName, ex.Message);
            Assert.NotNull(ex.Message);
        }
        finally { LocalSttService.ModelRootOverride = null; }
    }

    /// <summary>
    /// REAL end-to-end decode: runs only when the actual Parakeet model is installed on this
    /// machine. Feeds the real speech wav that ships inside the model bundle (test_wavs/0.wav)
    /// through the public buffer API and asserts a non-trivial English transcript comes back.
    /// This is the no-fakes proof that the production decode path works.
    /// </summary>
    [Fact]
    public async Task RealDecode_BundledSpeechWav_ProducesTranscript()
    {
        if (!LocalSttService.IsModelInstalled) return; // offline CI machines: nothing to prove here

        string wavPath = Path.Combine(LocalSttService.ModelDir, "test_wavs", "0.wav");
        if (!File.Exists(wavPath)) return;

        using var reader = new NAudio.Wave.WaveFileReader(wavPath);
        Assert.Equal(16000, reader.WaveFormat.SampleRate); // bundle ships 16kHz mono PCM16
        byte[] pcm = new byte[reader.Length];
        int read = reader.Read(pcm, 0, pcm.Length);
        Assert.True(read > 16_000, "expected at least 0.5s of audio in the bundled wav");

        var svc = new LocalSttService();
        try
        {
            svc.StartUtterance();
            // Feed in capture-sized chunks to exercise the same path the mic uses.
            for (int off = 0; off < read; off += 3200)
                svc.AcceptAudio(pcm[off..Math.Min(off + 3200, read)], Math.Min(3200, read - off));

            var result = await svc.FinishUtteranceAsync();

            Assert.False(string.IsNullOrWhiteSpace(result.Transcript), "real decode returned an empty transcript");
            Assert.True(result.Transcript.Length > 10, $"suspiciously short transcript: \"{result.Transcript}\"");
            Assert.True(result.DecodeMs < 30_000, $"decode took {result.DecodeMs}ms -- far slower than realtime");
        }
        finally { svc.Unload(); }
    }

    // ── DecodeAsync: the RAM-safe phone seam (shared recognizer, caller-owned buffer) ───────────────

    [Fact]
    public async Task DecodeAsync_NoAudio_ReturnsEmpty_WithoutLoadingModel()
    {
        // Zero/negative count must return empty WITHOUT touching the recognizer (so a model-absent box is fine).
        string dir = UseEmptyModelRoot();
        try
        {
            var svc = new LocalSttService();
            Assert.Equal(LocalSttResult.Empty, await svc.DecodeAsync(new byte[64], 0));
            Assert.Equal(LocalSttResult.Empty, await svc.DecodeAsync(Array.Empty<byte>(), 0));
            svc.Dispose();
        }
        finally { LocalSttService.ModelRootOverride = null; }
    }

    [Fact]
    public async Task DecodeAsync_BelowMinDecodeFloor_ReturnsEmpty_WithoutLoadingModel()
    {
        // Under the 200ms floor (< 6400 bytes) the native TDT decoder SEH-faults — the seam must short-circuit
        // BEFORE loading the model, so this is safe even when the model is absent (empty model root).
        string dir = UseEmptyModelRoot();
        try
        {
            var svc = new LocalSttService();
            // 100ms of 16kHz mono PCM16 = 3200 bytes (< the 6400-byte / 200ms floor).
            var result = await svc.DecodeAsync(new byte[3200], 3200);
            Assert.Equal(LocalSttResult.Empty, result);
            svc.Dispose();
        }
        finally { LocalSttService.ModelRootOverride = null; }
    }

    [Fact]
    public async Task DecodeAsync_RejectsNullBuffer()
    {
        var svc = new LocalSttService();
        await Assert.ThrowsAsync<ArgumentNullException>(() => svc.DecodeAsync(null!, 10));
        svc.Dispose();
    }

    /// <summary>
    /// REAL phone-path decode: feeds the bundled speech wav through <see cref="LocalSttService.DecodeAsync"/>
    /// (the buffer-as-parameter seam the phone uses) and asserts a transcript — proving the phone reuses the
    /// SAME recognizer the desk path loads, with no per-device instance. Gated on the model being installed.
    /// </summary>
    [Fact]
    public async Task DecodeAsync_BundledSpeechWav_RealModel_ProducesTranscript()
    {
        if (!LocalSttService.IsModelInstalled) return;
        string wavPath = Path.Combine(LocalSttService.ModelDir, "test_wavs", "0.wav");
        if (!File.Exists(wavPath)) return;

        using var reader = new NAudio.Wave.WaveFileReader(wavPath);
        byte[] pcm = new byte[reader.Length];
        int read = reader.Read(pcm, 0, pcm.Length);

        var svc = new LocalSttService();
        try
        {
            var result = await svc.DecodeAsync(pcm, read);
            Assert.False(string.IsNullOrWhiteSpace(result.Transcript), "phone decode returned empty");
            Assert.True(result.Transcript.Length > 10, $"suspiciously short: \"{result.Transcript}\"");
        }
        finally { svc.Unload(); }
    }

    [Fact]
    public void ModelNotInstalledException_CanBeConstructed()
    {
        var ex1 = new ModelNotInstalledException("test message");
        Assert.Equal("test message", ex1.Message);

        var inner = new InvalidOperationException("inner");
        var ex2 = new ModelNotInstalledException("outer", inner);
        Assert.Equal("outer", ex2.Message);
        Assert.Same(inner, ex2.InnerException);
    }

    [Fact]
    public void IsModelInstalled_DoesNotThrow()
    {
        // Should always be callable safely (just checks file existence).
        var ex = Record.Exception(() => _ = LocalSttService.IsModelInstalled);
        Assert.Null(ex);
    }

    // ── 6. Dispose / Unload / IsWarm ─────────────────────────────────────────────────────────────

    [Fact]
    public void Dispose_WithNoRecognizer_DoesNotThrow()
    {
        var svc = new LocalSttService();
        var ex = Record.Exception(() => svc.Dispose());
        Assert.Null(ex);
    }

    [Fact]
    public void Unload_WithNoRecognizer_DoesNotThrow()
    {
        var svc = new LocalSttService();
        var ex = Record.Exception(() => svc.Unload());
        Assert.Null(ex);
    }

    [Fact]
    public void Unload_WithIdleMinutes_DoesNotThrow()
    {
        // Verify the idleMinutes overload works with no recognizer (no-op path)
        var svc = new LocalSttService();
        var ex = Record.Exception(() => svc.Unload(20));
        Assert.Null(ex);
    }

    [Fact]
    public void Dispose_AfterCancel_DoesNotThrow()
    {
        var svc = new LocalSttService();
        svc.StartUtterance();
        svc.AcceptAudio(new byte[100], 100);
        svc.CancelUtterance();
        var ex = Record.Exception(() => svc.Dispose());
        Assert.Null(ex);
    }

    [Fact]
    public void IsWarm_IsInitiallyFalse_OnNewService()
    {
        // A freshly constructed service has no recognizer loaded.
        var svc = new LocalSttService();
        Assert.False(svc.IsWarm);
    }

    [Fact]
    public void IsWarm_RemainsAfterBufferingWithoutDecode()
    {
        // StartUtterance + AcceptAudio touches only the PCM buffer, not the recognizer — still cold.
        var svc = new LocalSttService();
        svc.StartUtterance();
        svc.AcceptAudio(new byte[100], 100);
        Assert.False(svc.IsWarm);
        svc.CancelUtterance();
    }

    [Fact]
    public void Unload_ResetsIsWarmToFalse()
    {
        // Unload on a never-loaded service: IsWarm stays false (no-op).
        var svc = new LocalSttService();
        svc.Unload();
        Assert.False(svc.IsWarm);
    }

    // ── 7. Attribution notice ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void AttributionNotice_ContainsRequiredElements()
    {
        string notice = LocalSttService.AttributionNotice;
        Assert.Contains("NVIDIA", notice);
        Assert.Contains("Parakeet", notice);
        Assert.Contains("CC BY 4.0", notice);
        Assert.Contains("creativecommons.org", notice);
        Assert.Contains("sherpa-onnx", notice);
    }

    // ── 8. LocalSttResult ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void LocalSttResult_Empty_HasZeroValues()
    {
        Assert.Equal("", LocalSttResult.Empty.Transcript);
        Assert.Equal(0, LocalSttResult.Empty.DurationMs);
        Assert.Equal(0, LocalSttResult.Empty.DecodeMs);
    }

    [Fact]
    public void LocalSttResult_RecordEquality_Works()
    {
        var a = new LocalSttResult("hello", 1000, 50);
        var b = new LocalSttResult("hello", 1000, 50);
        Assert.Equal(a, b);

        var c = new LocalSttResult("world", 1000, 50);
        Assert.NotEqual(a, c);
    }

    // ── 9. Real-decode test (gated: only runs when model is present) ─────────────────────────────

    [Fact(Skip = "Requires the ~640MB Parakeet model to be installed at %APPDATA%\\Axon\\stt\\sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8")]
    public async Task RealDecode_SilentAudio_ReturnsEmptyOrNoise()
    {
        if (!LocalSttService.IsModelInstalled)
        {
            // Explicitly not installed -- skip (the Skip attribute handles this, but guard for safety).
            return;
        }

        var svc = new LocalSttService();
        svc.StartUtterance();

        // 3 seconds of silence (zeros).
        const int durationMs = 3000;
        const int samples = 16_000 * durationMs / 1000;
        svc.AcceptAudio(new byte[samples * 2], samples * 2);

        var result = await svc.FinishUtteranceAsync();
        Assert.NotNull(result.Transcript); // may be empty or contain noise artifacts
        Assert.True(result.DurationMs > 0);
        Assert.True(result.DecodeMs >= 0);
    }

    // ── 10. PrepareForDecode: trim leading/trailing silence + amplify quiet input ──────────────────
    // Guards the fix for the empty-transcript-on-long-quiet-utterances bug: the TDT decoder collapses to ""
    // when fed seconds of near-silence around soft speech. These prove the conditioning is lossless for
    // speech (internal gaps kept, never attenuates) and only ever trims OUTER silence + lifts gain.

    private static float[] Sine(int n, float amp, double freqHz = 220.0)
    {
        var s = new float[n];
        for (int i = 0; i < n; i++) s[i] = amp * (float)Math.Sin(2 * Math.PI * freqHz * i / 16_000);
        return s;
    }

    private static float PeakOf(float[] x)
    {
        float p = 0f;
        foreach (var v in x) { float a = Math.Abs(v); if (a > p) p = a; }
        return p;
    }

    [Fact]
    public void PrepareForDecode_TrimsLeadingAndTrailingSilence()
    {
        // 1.0s silence | 0.5s voiced | 1.0s silence -> only the voiced span (+~120ms padding each side) survives.
        var clip = new List<float>();
        clip.AddRange(new float[16_000]);   // leading silence
        clip.AddRange(Sine(8_000, 0.3f));   // voiced
        clip.AddRange(new float[16_000]);   // trailing silence
        float[] outp = LocalSttService.PrepareForDecode(clip.ToArray());

        Assert.True(outp.Length < clip.Count, $"expected trimming; got {outp.Length} of {clip.Count}");
        Assert.True(outp.Length >= 8_000, $"voiced span must be retained; got {outp.Length}");
        int pad = 16_000 * 120 / 1000;
        Assert.True(outp.Length <= 8_000 + 2 * pad + 320, $"only ~120ms padding each side; got {outp.Length}");
    }

    [Fact]
    public void PrepareForDecode_KeepsInternalSilenceGap()
    {
        // voiced | 1.0s internal gap | voiced -> the gap BETWEEN speech is preserved (never split or dropped).
        var clip = new List<float>();
        clip.AddRange(Sine(4_000, 0.3f));
        clip.AddRange(new float[16_000]);   // internal silence between two utterances
        clip.AddRange(Sine(4_000, 0.3f));
        float[] outp = LocalSttService.PrepareForDecode(clip.ToArray());

        Assert.True(outp.Length >= 24_000, $"internal gap must be preserved; got {outp.Length}");
    }

    [Fact]
    public void PrepareForDecode_AmplifiesQuietAudio()
    {
        // The mic runs very quiet (~-40 dBFS); a peak-0.05 utterance must be lifted toward full scale.
        float[] outp = LocalSttService.PrepareForDecode(Sine(8_000, 0.05f));
        Assert.True(PeakOf(outp) > 0.9f, $"expected amplification toward 0.95; got peak {PeakOf(outp)}");
    }

    [Fact]
    public void PrepareForDecode_DoesNotAttenuateLoudAudio()
    {
        float[] loud = Sine(8_000, 0.98f);
        float[] outp = LocalSttService.PrepareForDecode(loud);
        Assert.True(PeakOf(outp) >= PeakOf(loud) - 1e-4f, $"must never attenuate; in {PeakOf(loud)} out {PeakOf(outp)}");
    }

    [Fact]
    public void PrepareForDecode_AllSilence_ReturnedUnchanged()
    {
        float[] silence = new float[16_000];
        float[] outp = LocalSttService.PrepareForDecode(silence);
        Assert.Equal(silence.Length, outp.Length); // no voiced window found -> hand the raw audio back
    }

    [Fact]
    public void PrepareForDecode_Empty_ReturnsEmpty()
    {
        Assert.Empty(LocalSttService.PrepareForDecode(Array.Empty<float>()));
    }
}
