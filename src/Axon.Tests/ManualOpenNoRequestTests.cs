using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="CompanionManager.ManualOpenNoRequest"/> (workstream C3a "ambient on open"): the deliberate,
/// manual hotkey press that starts a fresh session fires it exactly once per press, with nothing said yet —
/// this is the hook App.xaml.cs's throttled, silent status peek listens on. Mirrors the fakes in
/// <see cref="CompanionCancelTests"/> (no mocking framework, offline, deterministic).
/// </summary>
public sealed class ManualOpenNoRequestTests
{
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
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SendAudioAsync(byte[] pcm16) => Task.CompletedTask;
        public Task FinalizeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Blocks RunAsync forever (never reached in these tests — the press itself is what's asserted).</summary>
    private sealed class SlowOrchestrator : IReasoningOrchestrator
    {
        public async Task<string> RunAsync(string transcript, IReadOnlyList<ScreenshotResult>? screenshots, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return "unreachable";
        }
    }

    private static CompanionManager NewManager()
    {
        var settings = new AppSettings { EnableStreamingTts = false, EnableFollowUpWindow = false, SttProvider = "assemblyai" };
        return new CompanionManager(settings, new SlowOrchestrator(), tts: null, sttFactory: () => new FakeStt(), audio: new FakeAudio());
    }

    [Fact]
    public async Task PushToTalkPressed_FiresManualOpenNoRequest_Once()
    {
        var mgr = NewManager();
        int fires = 0;
        var states = new List<AppState>();
        mgr.ManualOpenNoRequest += () => fires++;
        mgr.StateChanged += (s, _) => states.Add(s);

        await mgr.OnPushToTalkPressed();

        Assert.Equal(1, fires);
        Assert.Equal(AppState.Listening, states[^1]);
    }

    [Fact]
    public async Task PushToTalkPressed_WhileAlreadyListening_DoesNotRefire()
    {
        // A second press while already Listening is ignored by the state guard (State != Idle) — no double-fire.
        var mgr = NewManager();
        int fires = 0;
        mgr.ManualOpenNoRequest += () => fires++;

        await mgr.OnPushToTalkPressed();
        await mgr.OnPushToTalkPressed();

        Assert.Equal(1, fires);
    }
}
