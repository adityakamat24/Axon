using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// The CANCEL affordance state-machine tests (2026-06-09): interrupting a turn WHILE the model is reasoning or a
/// tool is running (state Processing / island mode Thinking) — the gap the Speaking-only interrupt left. Drives
/// <see cref="CompanionManager"/> end-to-end through fakes (STT, TTS, audio, a SLOW orchestrator that blocks on
/// the turn token until cancelled), mirroring <see cref="VoiceLoopIntegrationTests"/>. Asserts that:
/// <list type="bullet">
///   <item><description><see cref="CompanionManager.CancelTurn"/> during a slow LLM round ends at Idle with NO
///   error surfaced, and the next hotkey press starts a fresh, usable Listening session (no wedge);</description></item>
///   <item><description>a hotkey press DURING Processing cancels the in-flight turn AND lands in Listening with a
///   fresh session token (barge-in semantics — the previously-uninterruptible case);</description></item>
///   <item><description>a double-cancel is harmless.</description></item>
/// </list>
/// EnableStreamingTts is false throughout (the proven non-streaming path); fully offline, no API spend.
/// </summary>
public sealed class CompanionCancelTests
{
    // ── fakes (mirror VoiceLoopIntegrationTests) ───────────────────────────────
    private sealed class FakeAudio : IAudioCapture
    {
        public event Action<byte[]>? AudioChunkAvailable;
        public event Action<float>? PowerLevelChanged;
        public event Action? CaptureLost;
        public void Start() { _ = AudioChunkAvailable; _ = PowerLevelChanged; _ = CaptureLost; }
        public void Stop() { }
        public void Dispose() { }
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
        public void FireInterim(string t) => InterimTranscriptReceived?.Invoke(t);
        public void FireFinal(string t) => FinalTranscriptReceived?.Invoke(t);
        public void FireReceiveLoopEnded() => ReceiveLoopEnded?.Invoke();
    }

    private sealed class FakeTts : ITtsProvider
    {
        public event Action? PlaybackStarting;
        public int SpeakCount { get; private set; }
        public int StopCount { get; private set; }
        public Task SpeakAsync(string text, CancellationToken ct = default)
        {
            SpeakCount++;
            PlaybackStarting?.Invoke();
            return Task.CompletedTask;
        }
        public void StopPlayback() => StopCount++;
        public void Dispose() { }
    }

    /// <summary>
    /// An orchestrator whose <c>RunAsync</c> BLOCKS until the turn token is cancelled, then throws OCE — modelling
    /// a long multi-round turn / a slow tool. Signals <see cref="Entered"/> the moment the turn enters Processing
    /// so the test can act exactly while it is in flight.
    /// </summary>
    private sealed class SlowOrchestrator : IReasoningOrchestrator
    {
        private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? ReceivedTranscript { get; private set; }
        public int RunCount { get; private set; }
        /// <summary>Resolves the moment the NEXT RunAsync call enters (re-armed each call so multiple turns work).</summary>
        public Task Entered => _entered.Task;
        public async Task<string> RunAsync(string transcript, IReadOnlyList<ScreenshotResult>? screenshots, CancellationToken ct = default)
        {
            RunCount++;
            ReceivedTranscript = transcript;
            var entered = _entered;
            _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); // re-arm for the next call
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); // unwinds with OCE on cancel
            return "unreachable";
        }
    }

    // ── (a) CancelTurn during a slow LLM round → Idle, no error, next press works ──

    [Fact]
    public async Task CancelTurn_DuringProcessing_EndsIdle_NoError_AndNextPressListens()
    {
        var orch = new SlowOrchestrator();
        var stt = new FakeStt();
        var settings = new AppSettings { EnableStreamingTts = false, EnableFollowUpWindow = false, SttProvider = "assemblyai" };
        var tts = new FakeTts();
        var states = new List<AppState>();
        var feedback = new List<string>();
        var mgr = new CompanionManager(settings, orch, tts, () => stt, new FakeAudio());
        mgr.StateChanged += (s, _) => states.Add(s);
        mgr.FeedbackReceived += f => feedback.Add(f);

        await mgr.OnPushToTalkPressed();
        stt.FireFinal("do the slow thing");
        Task entered = orch.Entered;                               // capture BEFORE release (re-armed on entry)
        Task release = mgr.OnPushToTalkReleased();
        await entered.WaitAsync(TimeSpan.FromSeconds(5));          // now in Processing (island = Thinking)
        Assert.Equal(AppState.Processing, states[^1]);

        mgr.CancelTurn();                                          // the cancel affordance fires

        await release.WaitAsync(TimeSpan.FromSeconds(5));          // the turn unwinds cleanly (no wedge)
        Assert.Equal(AppState.Idle, states[^1]);                  // back to rest
        Assert.Empty(feedback);                                    // QUIET outcome — no red error beat / apology
        Assert.Equal(0, tts.SpeakCount);                          // nothing was spoken

        // No wedge: a fresh press starts a brand-new Listening session.
        await mgr.OnPushToTalkPressed();
        Assert.Equal(AppState.Listening, states[^1]);
    }

    // ── (c) Hotkey press DURING Processing cancels AND lands in Listening with a usable session ──

    [Fact]
    public async Task HotkeyPress_DuringProcessing_Cancels_AndStartsUsableListeningSession()
    {
        var orch = new SlowOrchestrator();
        // A fresh STT client is built per session; track the latest so we can assert the barge-in session connected.
        FakeStt? latest = null;
        var settings = new AppSettings { EnableStreamingTts = false, EnableFollowUpWindow = false, SttProvider = "assemblyai" };
        var tts = new FakeTts();
        var states = new List<AppState>();
        var feedback = new List<string>();
        var mgr = new CompanionManager(settings, orch, tts, () => { latest = new FakeStt(); return latest; }, new FakeAudio());
        mgr.StateChanged += (s, _) => states.Add(s);
        mgr.FeedbackReceived += f => feedback.Add(f);

        await mgr.OnPushToTalkPressed();
        latest!.FireFinal("do the slow thing");
        Task entered1 = orch.Entered;
        Task release = mgr.OnPushToTalkReleased();
        await entered1.WaitAsync(TimeSpan.FromSeconds(5)); // Processing
        Assert.Equal(AppState.Processing, states[^1]);

        // The barge-in: a hotkey press while Processing now cancels the in-flight turn and starts listening.
        await mgr.OnPushToTalkPressed();

        await release.WaitAsync(TimeSpan.FromSeconds(5));          // the cancelled turn unwound
        Assert.Equal(AppState.Listening, states[^1]);             // landed in a fresh Listening session
        FakeStt session2 = latest!;                               // the barge-in session's STT
        Assert.True(session2.ConnectCount > 0);                   // it actually connected (usable)
        Assert.Empty(feedback);                                    // no error surfaced by the cancel

        // The session is genuinely usable: a transcript on the new session runs a fresh turn through the orchestrator.
        session2.FireFinal("ok new request");
        Task entered2 = orch.Entered;
        Task release2 = mgr.OnPushToTalkReleased();
        await entered2.WaitAsync(TimeSpan.FromSeconds(5));        // the NEW turn reached the orchestrator
        Assert.Equal("ok new request", orch.ReceivedTranscript); // with the new session's words
        Assert.Equal(2, orch.RunCount);                          // exactly two turns ran (original + barge-in)

        mgr.CancelTurn();                                         // tidy: unwind the second blocked turn
        await release2.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ── (e) Double-cancel is harmless ──

    [Fact]
    public async Task DoubleCancel_IsHarmless()
    {
        var orch = new SlowOrchestrator();
        var stt = new FakeStt();
        var settings = new AppSettings { EnableStreamingTts = false, EnableFollowUpWindow = false, SttProvider = "assemblyai" };
        var tts = new FakeTts();
        var states = new List<AppState>();
        var feedback = new List<string>();
        var mgr = new CompanionManager(settings, orch, tts, () => stt, new FakeAudio());
        mgr.StateChanged += (s, _) => states.Add(s);
        mgr.FeedbackReceived += f => feedback.Add(f);

        await mgr.OnPushToTalkPressed();
        stt.FireFinal("do the slow thing");
        Task entered = orch.Entered;
        Task release = mgr.OnPushToTalkReleased();
        await entered.WaitAsync(TimeSpan.FromSeconds(5));

        mgr.CancelTurn();
        mgr.CancelTurn();                                          // second cancel must not throw or re-fire work
        await release.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(AppState.Idle, states[^1]);
        Assert.Empty(feedback);

        // And a third cancel from a clean Idle state is a no-op (no extra StateChanged, no throw).
        int stateEventsBefore = states.Count;
        mgr.CancelTurn();
        Assert.Equal(stateEventsBefore, states.Count);            // already Idle → CancelTurn writes no new state
    }

    // ── CancelTurn from a clean Idle is a no-op ──

    [Fact]
    public void CancelTurn_WhenIdle_IsNoOp()
    {
        var orch = new SlowOrchestrator();
        var stt = new FakeStt();
        var settings = new AppSettings { EnableStreamingTts = false, SttProvider = "assemblyai" };
        var tts = new FakeTts();
        var states = new List<AppState>();
        var mgr = new CompanionManager(settings, orch, tts, () => stt, new FakeAudio());
        mgr.StateChanged += (s, _) => states.Add(s);

        mgr.CancelTurn(); // never entered a turn

        Assert.Empty(states); // no state transition at all
    }
}
