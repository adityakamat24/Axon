using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="CompanionManager.SubmitTypedTextAsync"/> (workstream W1 — the Command Center composer):
/// a typed desktop turn runs through the SAME §12 pipeline, returns the reply, settles back to Idle, and raises
/// both delivery events (TypedTurnCompleted → transcript, ReplyReady → island). It is Idle-gated exactly like
/// the phone remote turn: a voice turn in flight makes it a no-op (null). Mirrors the offline fakes in
/// <see cref="CompanionCancelTests"/> — no mocking framework, deterministic.
/// </summary>
public sealed class CommandCenterTypedTextTests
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
        public Task ConnectAsync(CancellationToken ct = default) { _ = InterimTranscriptReceived; _ = FinalTranscriptReceived; _ = ReceiveLoopEnded; return Task.CompletedTask; }
        public Task SendAudioAsync(byte[] pcm16) => Task.CompletedTask;
        public Task FinalizeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Returns a canned reply, echoing the transcript it was handed so the test can assert routing.</summary>
    private sealed class EchoOrchestrator : IReasoningOrchestrator
    {
        public string? Received { get; private set; }
        public string Reply { get; set; } = "here you go";
        public Task<string> RunAsync(string transcript, IReadOnlyList<ScreenshotResult>? screenshots, CancellationToken ct = default)
        {
            Received = transcript;
            return Task.FromResult(Reply);
        }
    }

    /// <summary>Blocks RunAsync forever (models a slow in-flight turn).</summary>
    private sealed class SlowOrchestrator : IReasoningOrchestrator
    {
        public async Task<string> RunAsync(string transcript, IReadOnlyList<ScreenshotResult>? screenshots, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return "unreachable";
        }
    }

    private static CompanionManager NewManager(IReasoningOrchestrator orch)
    {
        var settings = new AppSettings { EnableStreamingTts = false, EnableFollowUpWindow = false, SttProvider = "assemblyai" };
        return new CompanionManager(settings, orch, tts: null, sttFactory: () => new FakeStt(), audio: new FakeAudio());
    }

    [Fact]
    public async Task SubmitTypedText_FromIdle_RunsTurn_ReturnsReply_AndEndsIdle()
    {
        var orch = new EchoOrchestrator { Reply = "the weather is sunny" };
        var mgr = NewManager(orch);

        string? reply = await mgr.SubmitTypedTextAsync("what's the weather");

        Assert.Equal("the weather is sunny", reply);
        Assert.Equal("what's the weather", orch.Received);
        Assert.Equal(AppState.Idle, mgr.CurrentState);
    }

    [Fact]
    public async Task SubmitTypedText_Raises_TypedTurnCompleted_And_ReplyReady()
    {
        var mgr = NewManager(new EchoOrchestrator { Reply = "done" });
        string? typedUser = null, typedReply = null, islandReply = null;
        mgr.TypedTurnCompleted += (u, r) => { typedUser = u; typedReply = r; };
        mgr.ReplyReady += r => islandReply = r;

        await mgr.SubmitTypedTextAsync("  turn on the lights  ");

        Assert.Equal("turn on the lights", typedUser); // trimmed
        Assert.Equal("done", typedReply);
        Assert.Equal("done", islandReply);             // the island still narrates
    }

    [Fact]
    public async Task SubmitTypedText_WhileBusy_IsNoOp_ReturnsNull()
    {
        var mgr = NewManager(new SlowOrchestrator());

        // Enter a listening session (a voice turn owns the loop) — the loop is no longer Idle.
        await mgr.OnPushToTalkPressed();
        Assert.True(mgr.IsBusy);

        string? reply = await mgr.SubmitTypedTextAsync("do a typed thing");

        Assert.Null(reply);
    }

    [Fact]
    public async Task SubmitTypedText_EmptyOrWhitespace_IsNoOp()
    {
        var orch = new EchoOrchestrator();
        var mgr = NewManager(orch);

        Assert.Null(await mgr.SubmitTypedTextAsync(""));
        Assert.Null(await mgr.SubmitTypedTextAsync("   "));
        Assert.Null(orch.Received);                 // the orchestrator was never called
        Assert.Equal(AppState.Idle, mgr.CurrentState);
    }

    [Fact]
    public async Task SubmitTypedText_BlankOrchestratorReply_BecomesDone()
    {
        var mgr = NewManager(new EchoOrchestrator { Reply = "   " });

        string? reply = await mgr.SubmitTypedTextAsync("hello");

        Assert.Equal("Done.", reply);
        Assert.Equal(AppState.Idle, mgr.CurrentState);
    }
}
