using System;
using System.Threading;
using System.Threading.Tasks;
using Axon;
using Axon.Core;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// State-machine coverage for <see cref="MeetingNotesSession"/> (workstream F2) driven entirely by fakes — no
/// real audio device, no real recognizer, fully OFFLINE. Locks: start / duplicate-start, clean stop + recap,
/// "Me/Them" speaker tagging, interleaving by capture time, the 3-hour auto-stop bound, mic-loss teardown, and
/// mid-session model loss.
/// </summary>
public sealed class MeetingNotesSessionTests
{
    // ── Fakes ────────────────────────────────────────────────────────────────

    private sealed class FakeCapture : IAudioCapture
    {
        public event Action<byte[]>? AudioChunkAvailable;
        public event Action<float>? PowerLevelChanged;
        public event Action? CaptureLost;
        public bool Started;
        public bool ThrowOnStart;

        public void Start() { if (ThrowOnStart) throw new InvalidOperationException("no device"); Started = true; }
        public void Stop() => Started = false;
        public void Dispose() { }
        public void RaiseChunk(byte[] pcm) => AudioChunkAvailable?.Invoke(pcm);
        public void RaiseLost() => CaptureLost?.Invoke();
    }

    private sealed class Clock
    {
        public DateTime Now = new(2026, 7, 8, 12, 0, 0, DateTimeKind.Utc);
        public void Advance(TimeSpan by) => Now += by;
    }

    private static byte[] Pcm(int bytes, byte marker)
    {
        var b = new byte[bytes];
        Array.Fill(b, marker);
        return b;
    }

    // A decode delegate that maps the marker byte in the buffer to a speaker-distinct text.
    private static Func<byte[], int, CancellationToken, Task<string>> MarkerDecode() =>
        (pcm, count, ct) => Task.FromResult(count > 0 && pcm[0] == 2 ? "them-said" : "me-said");

    // ── Start / duplicate-start ───────────────────────────────────────────────

    [Fact]
    public void Start_Twice_Second_Is_NoOp()
    {
        var mic = new FakeCapture();
        var sys = new FakeCapture();
        var s = new MeetingNotesSession(mic, sys, (_, _, _) => Task.FromResult(""));
        Assert.True(s.Start());
        Assert.False(s.Start());   // duplicate start
        Assert.True(s.IsRunning);
        Assert.True(mic.Started);
    }

    [Fact]
    public async Task Start_MicOpenFailure_Returns_False_And_Ends()
    {
        var mic = new FakeCapture { ThrowOnStart = true };
        var sys = new FakeCapture();
        var s = new MeetingNotesSession(mic, sys, (_, _, _) => Task.FromResult(""));
        Assert.False(s.Start());
        Assert.False(s.IsRunning);
        var recap = await s.Completion;      // completes even on a failed start
        Assert.Equal(0, recap.LineCount);
    }

    // ── Clean stop + recap ────────────────────────────────────────────────────

    [Fact]
    public async Task Stop_Flushes_Tail_And_Builds_Recap()
    {
        var mic = new FakeCapture();
        var sys = new FakeCapture();
        var s = new MeetingNotesSession(mic, sys, (_, _, _) => Task.FromResult("hello team"));
        Assert.True(s.Start());

        // 1 s of mic audio — under the 20 s chunk boundary, so it is flushed on stop.
        mic.RaiseChunk(Pcm(MeetingChunker.BytesPerSecond, marker: 1));

        var recap = await s.StopAsync();
        Assert.Equal(MeetingEndReason.Stopped, s.EndReason);
        Assert.Equal(1, recap.LineCount);
        Assert.Equal(MeetingSpeaker.Me, recap.Lines[0].Speaker);
        Assert.Equal("hello team", recap.Lines[0].Text);
        Assert.False(s.IsRunning);
    }

    [Fact]
    public async Task Stop_When_Empty_Is_Idempotent()
    {
        var s = new MeetingNotesSession(new FakeCapture(), new FakeCapture(), (_, _, _) => Task.FromResult(""));
        s.Start();
        var r1 = await s.StopAsync();
        var r2 = await s.StopAsync();   // second stop returns the same completed recap
        Assert.Same(r1, r2);
        Assert.Equal(0, r1.LineCount);
    }

    // ── Speaker tagging + interleaving ────────────────────────────────────────

    [Fact]
    public async Task Mic_Is_Me_System_Is_Them_Interleaved_By_Time()
    {
        var clock = new Clock();
        var mic = new FakeCapture();
        var sys = new FakeCapture();
        var s = new MeetingNotesSession(mic, sys, MarkerDecode(), now: () => clock.Now);
        s.Start();

        mic.RaiseChunk(Pcm(MeetingChunker.BytesPerSecond, marker: 1));    // At ~ 0s → "Me: me-said"
        clock.Advance(TimeSpan.FromSeconds(5));
        sys.RaiseChunk(Pcm(MeetingChunker.BytesPerSecond, marker: 2));    // At ~ 5s → "Them: them-said"

        var recap = await s.StopAsync();
        Assert.Equal(2, recap.LineCount);
        Assert.Equal(MeetingSpeaker.Me, recap.Lines[0].Speaker);
        Assert.Equal("me-said", recap.Lines[0].Text);
        Assert.Equal(MeetingSpeaker.Them, recap.Lines[1].Speaker);
        Assert.Equal("them-said", recap.Lines[1].Text);
        Assert.Equal("Them: them-said", recap.Lines[1].Rendered);
    }

    // ── Auto-stop (3-hour bound) ──────────────────────────────────────────────

    [Fact]
    public async Task AutoStops_When_Bound_Exceeded()
    {
        var clock = new Clock();
        var s = new MeetingNotesSession(
            new FakeCapture(), new FakeCapture(), (_, _, _) => Task.FromResult(""),
            now: () => clock.Now, maxDuration: TimeSpan.FromSeconds(1));
        s.Start();
        Assert.True(s.IsRunning);

        clock.Advance(TimeSpan.FromSeconds(2));    // past the bound
        bool stopped = await s.TickForTestAsync();

        Assert.True(stopped);
        Assert.False(s.IsRunning);
        Assert.Equal(MeetingEndReason.AutoStopped, s.EndReason);
    }

    [Fact]
    public async Task Tick_Before_Bound_Does_Not_Stop()
    {
        var clock = new Clock();
        var s = new MeetingNotesSession(
            new FakeCapture(), new FakeCapture(), (_, _, _) => Task.FromResult(""),
            now: () => clock.Now, maxDuration: TimeSpan.FromHours(3));
        s.Start();
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(await s.TickForTestAsync());
        Assert.True(s.IsRunning);
        await s.StopAsync();
    }

    // ── Mic loss ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Mic_Loss_Ends_Session_Cleanly()
    {
        var mic = new FakeCapture();
        var sys = new FakeCapture();
        var s = new MeetingNotesSession(mic, sys, (_, _, _) => Task.FromResult(""));
        s.Start();

        mic.RaiseLost();   // device vanished
        var recap = await s.Completion;

        Assert.Equal(MeetingEndReason.MicLost, s.EndReason);
        Assert.False(s.IsRunning);
        Assert.NotNull(recap);
    }

    [Fact]
    public async Task System_Loss_Does_Not_End_Session()
    {
        var mic = new FakeCapture();
        var sys = new FakeCapture();
        var s = new MeetingNotesSession(mic, sys, (_, _, _) => Task.FromResult(""));
        s.Start();

        sys.RaiseLost();   // system audio dropped — mic side keeps going
        Assert.True(s.IsRunning);
        await s.StopAsync();
        Assert.Equal(MeetingEndReason.Stopped, s.EndReason);
    }

    // ── Model loss mid-session ────────────────────────────────────────────────

    [Fact]
    public async Task Model_Missing_MidSession_Ends_Cleanly()
    {
        var mic = new FakeCapture();
        var sys = new FakeCapture();
        var s = new MeetingNotesSession(
            mic, sys,
            (_, _, _) => throw new ModelNotInstalledException("model gone"),
            chunkSeconds: 1);   // 1 s chunk so the feed cuts + decodes immediately
        s.Start();

        mic.RaiseChunk(Pcm(MeetingChunker.BytesPerSecond + 1, marker: 1));   // > 1 s → immediate cut
        var recap = await s.Completion;

        Assert.Equal(MeetingEndReason.ModelMissing, s.EndReason);
        Assert.Equal(0, recap.LineCount);
    }
}
