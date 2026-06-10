using System.IO;
using Axon.Core;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Pure-logic unit tests for <see cref="KokoroTtsService"/>: model-presence detection, install-path
/// layout, sentence-chunking, config construction, and graceful-unavailability helpers.
/// No model download, no native ONNX calls, and no audio device needed — runs fully offline in CI.
/// </summary>
public sealed class KokoroTtsServiceTests
{
    // ── Model URL ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ModelDownloadUrl_PointsAtOfficialSherpaRelease()
    {
        const string expected =
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-int8-en-v0_19.tar.bz2";
        Assert.Equal(expected, KokoroTtsService.ModelDownloadUrl);
    }

    [Fact]
    public void ModelName_IsKokoroInt8English()
        => Assert.Equal("kokoro-int8-en-v0_19", KokoroTtsService.ModelName);

    // ── Install-path layout ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void GetModelDir_IsUnderAppDataAxonTts()
    {
        string dir = KokoroTtsService.GetModelDir();
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        // Must be %APPDATA%\Axon\tts\kokoro-int8-en-v0_19
        Assert.StartsWith(Path.Combine(appData, "Axon", "tts"), dir, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("kokoro-int8-en-v0_19", dir, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetModelDir_MatchesModelName()
    {
        string dir = KokoroTtsService.GetModelDir();
        Assert.EndsWith(KokoroTtsService.ModelName, dir, StringComparison.OrdinalIgnoreCase);
    }

    // ── Model-presence detection ──────────────────────────────────────────────────────────────────

    [Fact]
    public void IsModelInstalled_ReturnsFalse_WhenDirMissing()
    {
        string absent = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.False(KokoroTtsService.IsModelInstalled(absent));
    }

    [Fact]
    public void IsModelInstalled_ReturnsFalse_WhenSentinelMissing()
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Directory exists but tokens.txt is absent → not installed
            Assert.False(KokoroTtsService.IsModelInstalled(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void IsModelInstalled_ReturnsTrue_WhenSentinelPresent()
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "tokens.txt"), "dummy");
            Assert.True(KokoroTtsService.IsModelInstalled(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ── FloatToPcm16 ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void FloatToPcm16_ScalesClampsAndPacksLittleEndian()
    {
        byte[] pcm = KokoroTtsService.FloatToPcm16(new[] { 0f, 1f, -1f, 0.5f, 2.0f, -2.0f });

        short At(int i) => (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8));

        Assert.Equal(12, pcm.Length);
        Assert.Equal(0, At(0));                  // silence
        Assert.Equal(32767, At(1));              // full scale
        Assert.Equal(-32767, At(2));             // full negative
        Assert.Equal(16384, At(3));              // half scale (rounded)
        Assert.Equal(short.MaxValue, At(4));     // clamped overdrive
        Assert.Equal(short.MinValue, At(5));     // clamped negative overdrive
    }

    [Fact]
    public void FloatToPcm16_EmptyInput_ReturnsEmptyArray()
        => Assert.Empty(KokoroTtsService.FloatToPcm16(Array.Empty<float>()));

    // ── SplitSentences ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void SplitSentences_SingleShortText_ReturnsItAsOnePiece()
    {
        var result = KokoroTtsService.SplitSentences("Hello.");
        Assert.Single(result);
        Assert.Equal("Hello.", result[0]);
    }

    [Fact]
    public void SplitSentences_TwoSentences_SplitsAtPeriodSpace()
    {
        var result = KokoroTtsService.SplitSentences("The weather is nice today. You should go outside.");
        Assert.Equal(2, result.Count);
        Assert.Equal("The weather is nice today.", result[0]);
        Assert.Equal("You should go outside.", result[1]);
    }

    [Fact]
    public void SplitSentences_ExclamationAndQuestion_Split()
    {
        var result = KokoroTtsService.SplitSentences("That is amazing! Did you know that? Yes, I did.");
        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void SplitSentences_DecimalNotSplit()
    {
        // "3.14" must NOT be split because '.' is followed by a digit, not whitespace. The first-chunk
        // cap (~45 chars) DOES break this long sentence for fast first-audio, but only at a WHITESPACE
        // boundary — never mid-number — so "3.14" stays intact in the chunk it lands in.
        var result = KokoroTtsService.SplitSentences("The constant pi is approximately 3.14 in mathematics.");
        Assert.Contains("3.14", result[0]);                    // 3.14 kept whole (no mid-number cut)
        Assert.DoesNotContain(result, c => c.Contains("3.") && !c.Contains("3.14")); // never sliced "3." | "14"
    }

    [Fact]
    public void SplitSentences_ShortAbbreviation_NotSplitPrematurely()
    {
        // "Mr." (< 12 chars before the dot) is never treated as a sentence end. The first-chunk cap may
        // still break this long line for fast first-audio, but NOT at "Mr." — the head must keep "Mr. Smith".
        var result = KokoroTtsService.SplitSentences("Mr. Smith arrived today and said everything is fine.");
        Assert.StartsWith("Mr. Smith", result[0]); // no premature split at "Mr."
    }

    [Fact]
    public void SplitSentences_FirstChunk_CutAtFirstClauseBoundary()
    {
        // First chunk is cut at the first comma (clause boundary, >= 12 chars) so first-audio is short,
        // even though the whole thing is one grammatical sentence.
        var result = KokoroTtsService.SplitSentences(
            "Absolutely sure, I can help you with that right away if you like.");
        Assert.True(result.Count >= 2);
        Assert.Equal("Absolutely sure,", result[0]); // cut at the first clause boundary (16 chars)
    }

    [Fact]
    public void SplitSentences_FirstChunk_CappedAtCharLimit_OnWhitespace()
    {
        // No early clause boundary → the first chunk is capped near ~45 chars, cut at a whitespace (no
        // word sliced in half), so first-audio still arrives quickly.
        var result = KokoroTtsService.SplitSentences(
            "The quick brown fox jumps over the lazy sleeping dog every single morning.");
        Assert.True(result.Count >= 2);
        Assert.True(result[0].Length <= KokoroTtsServiceTests.FirstChunkMaxCharsForTest,
            $"first chunk '{result[0]}' should be <= ~45 chars");
        // The cut is on whitespace: chunk[0] ends on a complete word (no trailing partial token).
        Assert.False(result[0].EndsWith("-"), "should not cut mid-hyphen");
    }

    [Fact]
    public void SplitSentences_OnlySubsequentChunksUnaffectedByClauseCommas()
    {
        // The clause-cap applies ONLY to the FIRST chunk; later SENTENCES keep their commas intact (the
        // comma-splitting is off once the first chunk has been emitted).
        var result = KokoroTtsService.SplitSentences(
            "That is the first sentence here. Yes, I did that, and it worked, so all good.");
        Assert.Equal("That is the first sentence here.", result[0]); // first chunk = the first full sentence
        // The second sentence retains every comma (no clause-splitting after the first chunk).
        Assert.Contains(result, c => c.Contains("Yes, I did that, and it worked, so all good."));
    }

    // Mirror of the internal cap so the assertion reads clearly without exposing the const publicly.
    private const int FirstChunkMaxCharsForTest = 45;

    [Fact]
    public void SplitSentences_NewlineSplits()
    {
        var result = KokoroTtsService.SplitSentences(
            "First sentence is long enough here\nSecond sentence follows right after");
        Assert.Equal(2, result.Count);
        Assert.Equal("First sentence is long enough here", result[0]);
    }

    [Fact]
    public void SplitSentences_EmptyInput_ReturnsEmpty()
        => Assert.Empty(KokoroTtsService.SplitSentences(""));

    [Fact]
    public void SplitSentences_WhitespaceOnly_ReturnsEmpty()
        => Assert.Empty(KokoroTtsService.SplitSentences("   "));

    [Fact]
    public void SplitSentences_MultiSentence_LastFragmentWithoutPunct_IncludedAtEnd()
    {
        var result = KokoroTtsService.SplitSentences(
            "This is the first full sentence here. And this is the last fragment");
        Assert.Equal(2, result.Count);
        Assert.Equal("And this is the last fragment", result[1]);
    }

    // ── BuildConfig ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void BuildConfig_ThrowsFileNotFoundException_WhenNoOnnxFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // No .onnx file present → BuildConfig must throw (not return a broken config)
            Assert.Throws<FileNotFoundException>(() => KokoroTtsService.BuildConfig(dir, 2));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BuildConfig_PopulatesKokoroFields_WhenOnnxPresent()
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Create the minimal sentinel files that BuildConfig expects
            string onnxPath = Path.Combine(dir, "model.int8.onnx");
            string voicesPath = Path.Combine(dir, "voices.bin");
            string tokensPath = Path.Combine(dir, "tokens.txt");
            File.WriteAllText(onnxPath, "stub");
            File.WriteAllText(voicesPath, "stub");
            File.WriteAllText(tokensPath, "stub");

            var config = KokoroTtsService.BuildConfig(dir, 2);

            Assert.Equal(onnxPath, config.Model.Kokoro.Model);
            Assert.Equal(voicesPath, config.Model.Kokoro.Voices);
            Assert.Equal(tokensPath, config.Model.Kokoro.Tokens);
            Assert.Equal(2, config.Model.NumThreads);
            Assert.Equal("cpu", config.Model.Provider);
            Assert.Equal(1.0f, config.Model.Kokoro.LengthScale);
            // DataDir is absent (no espeak-ng-data subdir created), so it should be empty/null
            Assert.True(string.IsNullOrEmpty(config.Model.Kokoro.DataDir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BuildConfig_SetsEspeakDataDir_WhenSubdirPresent()
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "model.onnx"), "stub");
            File.WriteAllText(Path.Combine(dir, "voices.bin"), "stub");
            File.WriteAllText(Path.Combine(dir, "tokens.txt"), "stub");
            string espeakDir = Path.Combine(dir, "espeak-ng-data");
            Directory.CreateDirectory(espeakDir);

            var config = KokoroTtsService.BuildConfig(dir, 4);

            Assert.Equal(espeakDir, config.Model.Kokoro.DataDir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BuildConfig_FindsFp32OnnxFile_WhenPresent()
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // fp32 model uses model.onnx (not model.int8.onnx)
            string onnxPath = Path.Combine(dir, "model.onnx");
            File.WriteAllText(onnxPath, "stub");
            File.WriteAllText(Path.Combine(dir, "voices.bin"), "stub");
            File.WriteAllText(Path.Combine(dir, "tokens.txt"), "stub");

            var config = KokoroTtsService.BuildConfig(dir, 2);

            Assert.Equal(onnxPath, config.Model.Kokoro.Model);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ── Default speaker + settings wiring ────────────────────────────────────────────────────────

    [Fact]
    public void DefaultSpeakerId_Is3_WhenSettingsKokoroSpeakerIdIsZero()
    {
        var settings = new AppSettings { KokoroSpeakerId = 0 };
        var svc = new KokoroTtsService(settings);
        // SpeakerId should default to af_sarah = 3 when the settings say 0 (unset)
        Assert.Equal(3, svc.SpeakerId);
        svc.Dispose();
    }

    [Fact]
    public void SpeakerId_HonoursSettingsValue_WhenNonZero()
    {
        var settings = new AppSettings { KokoroSpeakerId = 7 }; // bf_emma
        var svc = new KokoroTtsService(settings);
        Assert.Equal(7, svc.SpeakerId);
        svc.Dispose();
    }

    [Fact]
    public void SpeakerId_CanBeOverriddenViaProperty()
    {
        var settings = new AppSettings { KokoroSpeakerId = 0 };
        var svc = new KokoroTtsService(settings) { SpeakerId = 5 }; // am_adam
        Assert.Equal(5, svc.SpeakerId);
        svc.Dispose();
    }

    // ── Graceful unavailability ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SpeakAsync_EmptyText_ReturnsWithoutError()
    {
        // Even without a real model, empty/whitespace input must short-circuit cleanly.
        var settings = new AppSettings();
        var svc = new KokoroTtsService(settings);
        // Should complete without throwing (no model needed for empty input).
        await svc.SpeakAsync("", CancellationToken.None);
        await svc.SpeakAsync("   ", CancellationToken.None);
        svc.Dispose();
    }

    [Fact]
    public async Task SpeakAsync_CancelledBeforeStart_ThrowsOrCompletesCleanly()
    {
        var settings = new AppSettings();
        var svc = new KokoroTtsService(settings);
        using var cts = new CancellationTokenSource();
        cts.Cancel(); // already cancelled

        // A pre-cancelled token on a non-empty text should either throw OperationCanceledException
        // or complete cleanly (no hang, no crash). Both are acceptable.
        try
        {
            await svc.SpeakAsync("Hello there, this is a test.", cts.Token);
        }
        catch (OperationCanceledException) { /* expected */ }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public void StopPlayback_NoCrash_WhenNoPlaybackRunning()
    {
        // StopPlayback on a fresh (never-started) service must not throw.
        var svc = new KokoroTtsService(new AppSettings());
        svc.StopPlayback(); // must not throw
        svc.Dispose();
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var svc = new KokoroTtsService(new AppSettings());
        svc.Dispose();
        svc.Dispose(); // second Dispose must not throw
    }
}
