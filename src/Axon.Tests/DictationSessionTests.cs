using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Dictate Anywhere SESSION state-machine tests: press → transcript → release drives the parallel dictation path
/// in <see cref="CompanionManager"/> through fakes (no real mic / STT / key input). Proves the deterministic
/// <see cref="DictationPostProcessor"/> is applied before insertion (via the insert seam), that "scratch that"
/// takes effect end-to-end, that a lost mic ends the hold cleanly with a gentle notice (no silent hang, no
/// insertion), that an empty decode says so instead of inserting nothing, and that a second press while already
/// dictating is a coherent no-op (hold semantics). Fully offline, $0.
/// </summary>
public sealed class DictationSessionTests
{
    // ── fakes ─────────────────────────────────────────────────────────────────────────────────────────────
    private sealed class FakeAudio : IAudioCapture
    {
        public event Action<byte[]>? AudioChunkAvailable;
        public event Action<float>? PowerLevelChanged;
        public event Action? CaptureLost;
        public bool Running { get; private set; }
        public void Start() { Running = true; _ = AudioChunkAvailable; _ = PowerLevelChanged; }
        public void Stop() { Running = false; }
        public void Dispose() { }
        public void FireCaptureLost() => CaptureLost?.Invoke();
    }

    private sealed class FakeStt : ISttProvider
    {
        public event Action<string>? InterimTranscriptReceived;
        public event Action<string>? FinalTranscriptReceived;
        public event Action? ReceiveLoopEnded;
        public int ConnectCount { get; private set; }
        public Task ConnectAsync(CancellationToken ct = default) { ConnectCount++; return Task.CompletedTask; }
        public Task SendAudioAsync(byte[] pcm16) => Task.CompletedTask;
        public Task FinalizeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void FireFinal(string t) { _ = InterimTranscriptReceived; FinalTranscriptReceived?.Invoke(t); }
        public void FireReceiveLoopEnded() => ReceiveLoopEnded?.Invoke();
    }

    private sealed class FakeTts : ITtsProvider
    {
        public event Action? PlaybackStarting;
        public Task SpeakAsync(string text, CancellationToken ct = default) { _ = PlaybackStarting; return Task.CompletedTask; }
        public void StopPlayback() { }
        public void Dispose() { }
    }

    private sealed class NoopOrchestrator : IReasoningOrchestrator
    {
        public Task<string> RunAsync(string transcript, IReadOnlyList<ScreenshotResult>? screenshots, CancellationToken ct = default)
            => Task.FromResult("");
    }

    private static CompanionManager NewManager(FakeStt stt, FakeAudio audio)
        => new CompanionManager(
            new AppSettings { EnableStreamingTts = false, SttProvider = "assemblyai" },
            new NoopOrchestrator(), new FakeTts(), () => stt, audio);

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs) await Task.Delay(10);
    }

    // ── (1) press → finals → release inserts the POST-PROCESSED text; scratch-that takes effect ────────────
    // Tone is environment-dependent (a terminal foreground → verbatim), so the assertion is tone-INDEPENDENT:
    // scratch-that drops the first segment in EVERY profile. A raw join (no post-processor) would keep "hello",
    // so this is the red-then-green proof for BOTH the post-processor wiring and scratch-that.
    [Fact]
    public async Task Release_InsertsPostProcessedText_WithScratchThatApplied()
    {
        var stt = new FakeStt();
        var audio = new FakeAudio();
        var mgr = NewManager(stt, audio);
        string? inserted = null;
        mgr.DictationInsertOverride = t => { inserted = t; return Task.CompletedTask; };

        await mgr.OnDictationPressedAsync();
        Assert.True(audio.Running);
        Assert.True(stt.ConnectCount > 0);
        stt.FireFinal("hello");
        stt.FireFinal("scratch that world");
        await mgr.OnDictationReleasedAsync();

        Assert.NotNull(inserted);
        Assert.DoesNotContain("hello", inserted, StringComparison.OrdinalIgnoreCase); // dropped by "scratch that"
        Assert.Contains("world", inserted, StringComparison.OrdinalIgnoreCase);       // survivor is inserted
        Assert.False(audio.Running);                                                  // session torn down
    }

    // ── (2) mic lost mid-hold ends the session cleanly, with a gentle notice and NO insertion ──────────────
    [Fact]
    public async Task MicLoss_MidDictation_EndsCleanly_Notifies_NoInsertion()
    {
        var stt = new FakeStt();
        var audio = new FakeAudio();
        var mgr = NewManager(stt, audio);
        string? inserted = null;
        var notices = new List<string>();
        var states = new List<bool>();
        mgr.DictationInsertOverride = t => { inserted = t; return Task.CompletedTask; };
        mgr.DictationNotice += notices.Add;
        mgr.DictationStateChanged += states.Add;

        await mgr.OnDictationPressedAsync();
        stt.FireFinal("some words that must not be injected");
        audio.FireCaptureLost();
        await WaitForAsync(() => states.Count >= 2);

        Assert.Contains("microphone disconnected", notices);
        Assert.Null(inserted);                          // the lost session injects nothing
        Assert.Equal(new[] { true, false }, states);    // it went active then cleanly inactive
        Assert.False(audio.Running);

        // The held key eventually returns a key-up: the late release must be a harmless no-op (still no insertion).
        await mgr.OnDictationReleasedAsync();
        Assert.Null(inserted);
    }

    // ── (3) empty decode SAYS SO (notice) instead of silently inserting nothing ────────────────────────────
    [Fact]
    public async Task EmptyDecode_Notifies_NothingHeard_NoInsertion()
    {
        var stt = new FakeStt();
        var audio = new FakeAudio();
        var mgr = NewManager(stt, audio);
        string? inserted = null;
        var notices = new List<string>();
        mgr.DictationInsertOverride = t => { inserted = t; return Task.CompletedTask; };
        mgr.DictationNotice += notices.Add;

        await mgr.OnDictationPressedAsync();
        stt.FireReceiveLoopEnded(); // ASR ended having heard nothing (settles the release wait immediately)
        await mgr.OnDictationReleasedAsync();

        Assert.Contains("nothing heard", notices);
        Assert.Null(inserted);
    }

    // ── (4) HOLD semantics: a second press while already dictating is ignored (one session at a time) ──────
    [Fact]
    public async Task SecondPress_WhileDictating_IsIgnored()
    {
        int builds = 0;
        FakeStt? latest = null;
        var audio = new FakeAudio();
        var mgr = new CompanionManager(
            new AppSettings { EnableStreamingTts = false, SttProvider = "assemblyai" },
            new NoopOrchestrator(), new FakeTts(),
            () => { builds++; latest = new FakeStt(); return latest; }, audio);
        var states = new List<bool>();
        string? inserted = null;
        mgr.DictationStateChanged += states.Add;
        mgr.DictationInsertOverride = t => { inserted = t; return Task.CompletedTask; };

        await mgr.OnDictationPressedAsync();  // starts the one session
        await mgr.OnDictationPressedAsync();  // ignored — still dictating

        Assert.Equal(1, builds);                 // no second ASR session was built
        Assert.Equal(new[] { true }, states);    // exactly one "active" edge

        latest!.FireFinal("wrap it up");
        await mgr.OnDictationReleasedAsync();     // the hold's release ends it
        Assert.Equal(new[] { true, false }, states);
        Assert.NotNull(inserted);                 // and it did insert on release
    }

    // ── (5) dictation only runs from Idle: it never preempts an active conversation turn ───────────────────
    [Fact]
    public async Task Dictation_DoesNotStart_WhenNotIdle()
    {
        var stt = new FakeStt();
        var audio = new FakeAudio();
        var mgr = NewManager(stt, audio);
        var states = new List<bool>();
        mgr.DictationStateChanged += states.Add;

        await mgr.OnPushToTalkPressed();          // enter a conversation session (state → Listening)
        await mgr.OnDictationPressedAsync();       // must be refused while a turn owns the mic

        Assert.Empty(states);                      // dictation never went active — conversation always wins
    }
}
