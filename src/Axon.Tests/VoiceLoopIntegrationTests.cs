using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// The full voice-loop state-machine test (Batch 6 — the previously-missing layer): drives
/// <see cref="CompanionManager"/> end-to-end through fakes for STT, TTS, audio capture, and the reasoning
/// orchestrator (the internal test ctor), with NO real audio hardware or network. Asserts the
/// Idle→Listening→Processing→Speaking→Idle transition sequence on the happy path, and the two failure paths
/// (no speech heard, reasoning error) which must end at Idle WITHOUT ever speaking. EnableStreamingTts is
/// false throughout so the proven non-streaming path is exercised. Fully offline — no API spend.
/// </summary>
public sealed class VoiceLoopIntegrationTests
{
    // ── fakes ──────────────────────────────────────────────────────────────────
    private sealed class FakeAudio : IAudioCapture
    {
        public event Action<byte[]>? AudioChunkAvailable;
        public event Action<float>? PowerLevelChanged;
        public event Action? CaptureLost;
        public void Start() { _ = AudioChunkAvailable; _ = PowerLevelChanged; _ = CaptureLost; } // no real device
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class FakeStt : ISttProvider
    {
        public event Action<string>? InterimTranscriptReceived;
        public event Action<string>? FinalTranscriptReceived;
        public event Action? ReceiveLoopEnded;
        public bool Connected { get; private set; }
        public Task ConnectAsync(CancellationToken ct = default) { Connected = true; return Task.CompletedTask; }
        public Task SendAudioAsync(byte[] pcm16) => Task.CompletedTask;
        public Task FinalizeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        // The events can only be raised from inside the declaring type, so expose firing helpers for the test.
        public void FireInterim(string t) => InterimTranscriptReceived?.Invoke(t);
        public void FireFinal(string t) => FinalTranscriptReceived?.Invoke(t);
        public void FireReceiveLoopEnded() => ReceiveLoopEnded?.Invoke();
    }

    private sealed class FakeTts : ITtsProvider
    {
        public event Action? PlaybackStarting;
        public int SpeakCount { get; private set; }
        public string? SpokenText { get; private set; }
        public Task SpeakAsync(string text, CancellationToken ct = default)
        {
            SpeakCount++;
            SpokenText = text;
            PlaybackStarting?.Invoke(); // mirror the real service: audio "starts" → companion flips to Speaking
            return Task.CompletedTask;
        }
        public void StopPlayback() { }
        public void Dispose() { }
    }

    private sealed class ScriptedOrchestrator : IReasoningOrchestrator
    {
        private readonly string? _reply;
        private readonly Exception? _throw;
        public string? ReceivedTranscript { get; private set; }
        public ScriptedOrchestrator(string reply) => _reply = reply;
        public ScriptedOrchestrator(Exception toThrow) => _throw = toThrow;
        public Task<string> RunAsync(string transcript, IReadOnlyList<ScreenshotResult>? screenshots, CancellationToken ct = default)
        {
            ReceivedTranscript = transcript;
            if (_throw is not null) throw _throw;
            return Task.FromResult(_reply!);
        }
    }

    private static (CompanionManager mgr, FakeStt stt, FakeTts tts, List<AppState> states, List<string> feedback)
        Build(IReasoningOrchestrator orch)
    {
        // Explicitly select AssemblyAI so these tests exercise the streaming STT path they were
        // written for, regardless of whether the local Parakeet model is installed on the machine.
        var settings = new AppSettings { EnableStreamingTts = false, SttProvider = "assemblyai" };
        var stt = new FakeStt();
        var tts = new FakeTts();
        var mgr = new CompanionManager(settings, orch, tts, () => stt, new FakeAudio());
        var states = new List<AppState>();
        var feedback = new List<string>();
        mgr.StateChanged += (s, _) => states.Add(s);
        mgr.FeedbackReceived += f => feedback.Add(f);
        return (mgr, stt, tts, states, feedback);
    }

    [Fact]
    public async Task HappyPath_RunsFullStateMachine_AndSpeaksTheReply()
    {
        var orch = new ScriptedOrchestrator("Hello there.");
        var (mgr, stt, tts, states, _) = Build(orch);

        await mgr.OnPushToTalkPressed();
        Assert.True(stt.Connected);
        Assert.Equal(AppState.Listening, states[^1]);

        stt.FireFinal("what time is it");   // resolve the transcript before release
        await mgr.OnPushToTalkReleased();

        Assert.Equal(new[] { AppState.Listening, AppState.Processing, AppState.Speaking, AppState.Idle }, states);
        Assert.Equal("Hello there.", tts.SpokenText);
        Assert.Equal(1, tts.SpeakCount);
        Assert.Equal("what time is it", orch.ReceivedTranscript);
    }

    [Fact]
    public async Task NoSpeech_EmptyFinal_GivesFeedback_AndNeverSpeaks()
    {
        var orch = new ScriptedOrchestrator("unused");
        var (mgr, stt, tts, states, feedback) = Build(orch);

        await mgr.OnPushToTalkPressed();
        stt.FireFinal("");                  // silence
        await mgr.OnPushToTalkReleased();

        Assert.Equal(new[] { AppState.Listening, AppState.Processing, AppState.Idle }, states); // no Speaking
        Assert.Contains("didn't catch that", feedback);
        Assert.Equal(0, tts.SpeakCount);
        Assert.Null(orch.ReceivedTranscript); // RunAsync never called
    }

    [Fact]
    public async Task NoSpeech_SocketClosedWithNoFinal_GivesFeedback_AndNeverSpeaks()
    {
        var orch = new ScriptedOrchestrator("unused");
        var (mgr, stt, tts, states, feedback) = Build(orch);

        await mgr.OnPushToTalkPressed();
        stt.FireReceiveLoopEnded();         // socket closed before any final transcript
        await mgr.OnPushToTalkReleased();

        Assert.Equal(new[] { AppState.Listening, AppState.Processing, AppState.Idle }, states);
        Assert.Contains("didn't catch that", feedback);
        Assert.Equal(0, tts.SpeakCount);
    }

    [Fact]
    public async Task ReasoningError_SurfacesCauseSpecificMessage_AndNeverSpeaks()
    {
        var boom = new Exception("401 unauthorized");
        var orch = new ScriptedOrchestrator(boom);
        var (mgr, stt, tts, states, feedback) = Build(orch);

        await mgr.OnPushToTalkPressed();
        stt.FireFinal("hello");
        await mgr.OnPushToTalkReleased();

        Assert.Equal(new[] { AppState.Listening, AppState.Processing, AppState.Idle }, states); // no Speaking
        // The companion surfaces EXACTLY what the classifier says for this exception (not hardcoded here).
        Assert.Contains(Axon.Reasoning.LlmErrorClassifier.Classify(boom).SpokenMessage, feedback);
        Assert.Equal(0, tts.SpeakCount);
    }
}
