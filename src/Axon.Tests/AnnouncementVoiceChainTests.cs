using Axon;
using Axon.Core;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Bug 2: a fired reminder/timer (and a finished build) must announce through the SAME backoff-aware voice
/// chain the reply path uses — NOT a bare <c>_tts.SpeakAsync</c> that ignores the ElevenLabs quota backoff and
/// has no local fallback (the live "[Reminders] announce TTS failed: 401 quota_exceeded" with silence). These
/// drive the public announce methods through fakes (no audio/network) and prove the chain selection.
/// </summary>
public sealed class AnnouncementVoiceChainTests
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
        public ValueTask DisposeAsync() { _ = InterimTranscriptReceived; _ = FinalTranscriptReceived; _ = ReceiveLoopEnded; return ValueTask.CompletedTask; }
    }

    /// <summary>A TTS fake whose SpeakAsync can be told to throw (e.g. an ElevenLabs quota 401) and records calls.</summary>
    private sealed class FakeTts : ITtsProvider
    {
        private readonly string? _throwMessage;
        public FakeTts(string? throwMessage = null) => _throwMessage = throwMessage;
        public event Action? PlaybackStarting;
        public int SpeakCount { get; private set; }
        public string? SpokenText { get; private set; }
        public Task SpeakAsync(string text, CancellationToken ct = default)
        {
            SpeakCount++;
            SpokenText = text;
            if (_throwMessage is not null) throw new Exception(_throwMessage);
            PlaybackStarting?.Invoke();
            return Task.CompletedTask;
        }
        public void StopPlayback() { }
        public void Dispose() { }
    }

    private sealed class CountingOrchestrator : IReasoningOrchestrator
    {
        public Task<string> RunAsync(string transcript, IReadOnlyList<ScreenshotResult>? screenshots, CancellationToken ct = default)
            => Task.FromResult("");
    }

    private static CompanionManager Build(FakeTts primary, FakeTts? localBackup)
    {
        var settings = new AppSettings { EnableStreamingTts = false, EnableFastPath = false, SttProvider = "assemblyai" };
        var mgr = new CompanionManager(settings, new CountingOrchestrator(), primary, () => new FakeStt(), new FakeAudio())
        {
            LocalTts = localBackup,
        };
        return mgr;
    }

    [Fact]
    public async Task Reminder_WhenElevenLabsInBackoff_AnnouncesViaLocalBackup_NotPrimary()
    {
        var primary = new FakeTts();
        var local = new FakeTts();
        var mgr = Build(primary, local);
        mgr.ArmLocalTtsPrimary(); // simulate the quota backoff being armed (no ElevenLabs credits)

        await mgr.AnnounceReminderAsync("stand up and stretch");

        Assert.Equal(0, primary.SpeakCount);           // the doomed ElevenLabs round-trip is skipped
        Assert.Equal(1, local.SpeakCount);             // the free local voice (Kokoro) speaks it audibly
        Assert.Contains("stand up and stretch", local.SpokenText);
    }

    [Fact]
    public async Task Reminder_WhenElevenLabsThrowsQuota401_FallsBackToLocal()
    {
        var primary = new FakeTts(throwMessage: "ElevenLabs error 401 (quota_exceeded)");
        var local = new FakeTts();
        var mgr = Build(primary, local);
        // No backoff armed: the announce tries ElevenLabs first, which 401s, then falls back to local.

        await mgr.AnnounceReminderAsync("one minute timer is done");

        Assert.Equal(1, primary.SpeakCount); // attempted ElevenLabs once
        Assert.Equal(1, local.SpeakCount);   // then spoke via the local backup (the live timer would now be heard)
        Assert.Contains("one minute timer is done", local.SpokenText);
    }

    [Fact]
    public async Task Build_WhenElevenLabsInBackoff_AnnouncesViaLocalBackup()
    {
        var primary = new FakeTts();
        var local = new FakeTts();
        var mgr = Build(primary, local);
        mgr.ArmLocalTtsPrimary();

        await mgr.AnnounceBuildAsync("Build finished — 12 files changed.");

        Assert.Equal(0, primary.SpeakCount);
        Assert.Equal(1, local.SpeakCount);
        Assert.Contains("Build finished", local.SpokenText);
    }

    [Fact]
    public async Task Reminder_WithNoBackoffAndHealthyPrimary_UsesPrimary()
    {
        var primary = new FakeTts();
        var local = new FakeTts();
        var mgr = Build(primary, local);

        await mgr.AnnounceReminderAsync("call mom");

        Assert.Equal(1, primary.SpeakCount); // ElevenLabs leads when it works and there's no backoff
        Assert.Equal(0, local.SpeakCount);
    }
}
