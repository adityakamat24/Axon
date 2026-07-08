using Axon;
using Axon.Core;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Voice-path resilience (Workstream A5): the mic can die mid-session (a Bluetooth headset drops), Start() can
/// throw on a device-less machine, and six background sources share ONE TTS engine. These drive
/// <see cref="CompanionManager"/> through hand-rolled fakes (no audio/network, no mocking framework — the
/// CompanionCancelTests convention) and prove: a capture-loss aborts the in-flight turn to Idle with a distinct
/// notice; a Start() failure surfaces feedback (not a silent revert); and concurrent announcements are serialized.
/// </summary>
public sealed class VoiceResilienceTests
{
    // ── fakes ───────────────────────────────────────────────────────────────────
    private sealed class RaisableAudio : IAudioCapture
    {
        public bool ThrowOnStart;
        public event Action<byte[]>? AudioChunkAvailable;
        public event Action<float>? PowerLevelChanged;
        public event Action? CaptureLost;
        public void Start()
        {
            _ = AudioChunkAvailable; _ = PowerLevelChanged; _ = CaptureLost;
            if (ThrowOnStart) throw new InvalidOperationException("no capture device");
        }
        public void Stop() { }
        public void Dispose() { }
        /// <summary>Simulates WASAPI RecordingStopped firing on an unexpected device disconnect.</summary>
        public void RaiseCaptureLost() => CaptureLost?.Invoke();
    }

    private sealed class FakeStt : ISttProvider
    {
        public event Action<string>? InterimTranscriptReceived;
        public event Action<string>? FinalTranscriptReceived;
        public event Action? ReceiveLoopEnded;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SendAudioAsync(byte[] pcm16) => Task.CompletedTask;
        public Task FinalizeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync()
        { _ = InterimTranscriptReceived; _ = FinalTranscriptReceived; _ = ReceiveLoopEnded; return ValueTask.CompletedTask; }
    }

    private sealed class FakeTts : ITtsProvider
    {
        public event Action? PlaybackStarting;
        public Task SpeakAsync(string text, CancellationToken ct = default) { PlaybackStarting?.Invoke(); return Task.CompletedTask; }
        public void StopPlayback() { }
        public void Dispose() { }
    }

    private sealed class NoopOrchestrator : IReasoningOrchestrator
    {
        public Task<string> RunAsync(string transcript, IReadOnlyList<ScreenshotResult>? screenshots, CancellationToken ct = default)
            => Task.FromResult("");
    }

    /// <summary>
    /// A TTS fake that records the MAX overlap of concurrent SpeakAsync calls. It deliberately does NOT fire
    /// PlaybackStarting (so State never flips to Speaking) — this isolates the announce SPEAK-GATE as the only
    /// serialization under test, and the fixed-length Task.Delay guarantees both callers are inside the window
    /// together iff they were allowed to overlap.
    /// </summary>
    private sealed class ConcurrencyTts : ITtsProvider
    {
        private readonly object _lock = new();
        private int _active;
        public int MaxConcurrent { get; private set; }
        public int SpeakCount { get; private set; }
        public event Action? PlaybackStarting;
        public async Task SpeakAsync(string text, CancellationToken ct = default)
        {
            lock (_lock) { _active++; SpeakCount++; if (_active > MaxConcurrent) MaxConcurrent = _active; }
            try { await Task.Delay(60, ct).ConfigureAwait(false); }
            finally { lock (_lock) { _active--; } }
        }
        public void StopPlayback() { }
        public void Dispose() => _ = PlaybackStarting;
    }

    private static AppSettings VoiceSettings() =>
        new AppSettings { EnableStreamingTts = false, EnableFollowUpWindow = false, EnableFastPath = false, SttProvider = "assemblyai" };

    // ── (1) capture-loss during Listening aborts the turn to Idle with a distinct message ──

    [Fact]
    public async Task CaptureLost_DuringListening_AbortsToIdle_WithDistinctMessage()
    {
        var audio = new RaisableAudio();
        var states = new List<AppState>();
        var feedback = new List<string>();
        var mgr = new CompanionManager(VoiceSettings(), new NoopOrchestrator(), new FakeTts(), () => new FakeStt(), audio);
        mgr.StateChanged += (s, _) => states.Add(s);
        mgr.FeedbackReceived += f => feedback.Add(f);

        await mgr.OnPushToTalkPressed();
        Assert.Equal(AppState.Listening, states[^1]); // mic hot, waiting for speech

        audio.RaiseCaptureLost();                      // the headset drops mid-session

        Assert.Equal(AppState.Idle, states[^1]);       // aborted cleanly, not wedged in Listening
        Assert.Contains(feedback, f => f.Contains("microphone disconnected"));
    }

    // ── (2) Start() failure surfaces feedback instead of a silent revert to Idle ──

    [Fact]
    public async Task MicStartFailure_RaisesFeedback_AndReturnsIdle()
    {
        var audio = new RaisableAudio { ThrowOnStart = true };
        var states = new List<AppState>();
        var feedback = new List<string>();
        var mgr = new CompanionManager(VoiceSettings(), new NoopOrchestrator(), new FakeTts(), () => new FakeStt(), audio);
        mgr.StateChanged += (s, _) => states.Add(s);
        mgr.FeedbackReceived += f => feedback.Add(f);

        await mgr.OnPushToTalkPressed();

        Assert.Equal(AppState.Idle, states[^1]);       // reverted after the Listening flash
        Assert.Contains(feedback, f => f.Contains("microphone unavailable"));
    }

    // ── (3) two concurrent announcements are serialized (never speak through the shared engine at once) ──

    [Fact]
    public async Task ConcurrentAnnouncements_AreSerialized_NeverOverlap()
    {
        var tts = new ConcurrencyTts();
        var mgr = new CompanionManager(VoiceSettings(), new NoopOrchestrator(), tts, () => new FakeStt(), new RaisableAudio());

        // Both fire near-simultaneously while Idle (the six-sources-one-engine race). The speak-gate must
        // serialize them so they never overlap in the shared player.
        Task a = mgr.AnnounceReminderAsync("stand up and stretch");
        Task b = mgr.AnnounceBuildAsync("Build finished — 12 files changed.");
        await Task.WhenAll(a, b);

        Assert.Equal(1, tts.MaxConcurrent); // never two speakers at once
        Assert.Equal(2, tts.SpeakCount);    // both were still spoken, back-to-back
    }
}
