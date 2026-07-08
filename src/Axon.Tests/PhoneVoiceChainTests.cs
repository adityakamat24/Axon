using Axon;
using Axon.Core;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// The phone reply-audio fallback ORDER must mirror the desk voice: ElevenLabs MP3 ONLY when it is the healthy
/// primary, otherwise the FREE local voice as WAV; and NEVER silently voiceless (all-fail → empty bytes, text
/// still renders). These drive <see cref="CompanionManager.SynthesizeForPhoneAsync"/> through fakes (no
/// audio/network) and assert which source was used and the media type returned.
/// </summary>
public sealed class PhoneVoiceChainTests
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

    /// <summary>A local voice fake that implements BOTH the player and the WAV seam the phone uses.</summary>
    private sealed class FakeLocalTts : ITtsProvider, IWavTts
    {
        public event Action? PlaybackStarting;
        public int WavCount { get; private set; }
        public string? WavText { get; private set; }
        private readonly byte[] _bytes;
        public FakeLocalTts(byte[]? bytes = null) => _bytes = bytes ?? new byte[] { 9, 9, 9, 9 };
        public Task SpeakAsync(string text, CancellationToken ct = default) { PlaybackStarting?.Invoke(); return Task.CompletedTask; }
        public void StopPlayback() { }
        public void Dispose() { }
        public Task<byte[]> GenerateWavAsync(string text, CancellationToken ct = default)
        {
            WavCount++; WavText = text; return Task.FromResult(_bytes);
        }
    }

    private sealed class CountingOrchestrator : IReasoningOrchestrator
    {
        public Task<string> RunAsync(string transcript, IReadOnlyList<ScreenshotResult>? screenshots, CancellationToken ct = default)
            => Task.FromResult("");
    }

    private static CompanionManager Build(FakeLocalTts? local, Func<string, CancellationToken, Task<byte[]>>? remote11L)
    {
        var settings = new AppSettings { EnableStreamingTts = false, EnableFastPath = false, SttProvider = "assemblyai" };
        return new CompanionManager(settings, new CountingOrchestrator(), new FakeLocalTts(), () => new FakeStt(), new FakeAudio())
        {
            LocalTts = local,
            RemoteElevenLabsSynth = remote11L,
        };
    }

    [Fact]
    public async Task LocalPrimary_VoicesWithLocalWav_NeverTouchesElevenLabs()
    {
        int elCalls = 0;
        var local = new FakeLocalTts();
        var mgr = Build(local, (t, c) => { elCalls++; return Task.FromResult(new byte[] { 1, 2, 3 }); });
        mgr.ArmLocalTtsPrimary(); // TtsProvider=local / no key: ElevenLabs never attempted first

        var audio = await mgr.SynthesizeForPhoneAsync("hello phone");

        Assert.Equal(0, elCalls);                 // the dead/secondary ElevenLabs round-trip is skipped
        Assert.Equal(1, local.WavCount);          // the FREE local voice produced the WAV
        Assert.Equal("audio/wav", audio.Mime);
        Assert.NotEmpty(audio.Bytes);
        Assert.Contains("hello phone", local.WavText);
    }

    [Fact]
    public async Task ElevenLabsHealthyPrimary_VoicesWithMp3()
    {
        var local = new FakeLocalTts();
        var mgr = Build(local, (t, c) => Task.FromResult(new byte[] { 1, 2, 3, 4 }));
        // No backoff armed and a remote synth wired ⇒ ElevenLabs is the healthy primary.

        var audio = await mgr.SynthesizeForPhoneAsync("hi");

        Assert.Equal("audio/mpeg", audio.Mime);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, audio.Bytes);
        Assert.Equal(0, local.WavCount); // local not needed when ElevenLabs leads
    }

    [Fact]
    public async Task ElevenLabsQuota401_FallsBackToLocalWav_AndArmsBackoff()
    {
        int elCalls = 0;
        var local = new FakeLocalTts();
        var mgr = Build(local, (t, c) => { elCalls++; throw new Exception("ElevenLabs error 401 (quota_exceeded)"); });

        var first = await mgr.SynthesizeForPhoneAsync("turn one");
        Assert.Equal(1, elCalls);            // attempted once
        Assert.Equal("audio/wav", first.Mime);
        Assert.Equal(1, local.WavCount);     // fell back to local

        // Backoff now armed → the next phone turn goes STRAIGHT to local (no second doomed round-trip).
        var second = await mgr.SynthesizeForPhoneAsync("turn two");
        Assert.Equal(1, elCalls);            // still 1 — ElevenLabs was skipped this turn
        Assert.Equal(2, local.WavCount);
        Assert.Equal("audio/wav", second.Mime);
    }

    [Fact]
    public async Task NoLocalVoiceAndElevenLabsDead_ReturnsEmpty_NeverThrows()
    {
        // Local primary armed but NO local engine and NO remote synth → text-only (empty bytes), never silent error.
        var mgr = Build(local: null, remote11L: null);
        mgr.ArmLocalTtsPrimary();

        var audio = await mgr.SynthesizeForPhoneAsync("reply");
        Assert.Empty(audio.Bytes);
    }

    [Fact]
    public async Task EmptyText_ReturnsEmpty()
    {
        var mgr = Build(new FakeLocalTts(), (t, c) => Task.FromResult(new byte[] { 1 }));
        var audio = await mgr.SynthesizeForPhoneAsync("   ");
        Assert.Empty(audio.Bytes);
    }

    [Fact]
    public async Task ElevenLabsReturnsEmpty_FallsBackToLocalWav()
    {
        var local = new FakeLocalTts();
        var mgr = Build(local, (t, c) => Task.FromResult(Array.Empty<byte>())); // healthy but yields nothing
        var audio = await mgr.SynthesizeForPhoneAsync("hi");
        Assert.Equal("audio/wav", audio.Mime);
        Assert.Equal(1, local.WavCount);
    }
}
