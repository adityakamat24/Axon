using System.Diagnostics;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Locks the contract of the streaming-TTS first-audio watchdog (<see cref="ElevenLabsStreamingService.WatchFirstAudioAsync"/>),
/// added after the owner hit a ~60s freeze: the ElevenLabs account ran out of TTS quota, so the (prewarmed)
/// WebSocket connected but the server never sent audio — and because PlaybackStarting never fired, the state
/// stayed Processing (no barge-in possible) for the entire 60s budget. The watchdog cancels the turn's timeout CTS
/// when NO audio has begun within the window, so the speak path fails fast → HTTP fallback / on-island text →
/// quick recovery to Idle. It must NOT cancel when audio is flowing, and must bow out on a barge-in. Fully
/// offline, deterministic, fast (no real socket, tiny timeouts).
/// </summary>
public sealed class TtsFirstAudioWatchdogTests
{
    [Fact]
    public async Task NoAudioWithinWindow_CancelsTheTimeout()
    {
        using var timeoutCts = new CancellationTokenSource();
        var neverStarts = new TaskCompletionSource(); // audio never begins (dead socket / quota exhausted)

        await ElevenLabsStreamingService.WatchFirstAudioAsync(neverStarts.Task, timeoutCts, timeoutMs: 40, CancellationToken.None);

        Assert.True(timeoutCts.IsCancellationRequested, "watchdog should cancel when no audio arrives in time");
    }

    [Fact]
    public async Task AudioStartedBeforeWindow_DoesNotCancel()
    {
        using var timeoutCts = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        started.SetResult(); // PlaybackStarting already fired — audio is flowing

        await ElevenLabsStreamingService.WatchFirstAudioAsync(started.Task, timeoutCts, timeoutMs: 40, CancellationToken.None);

        Assert.False(timeoutCts.IsCancellationRequested, "watchdog must never cut off a reply that is already speaking");
    }

    [Fact]
    public async Task AudioStartsMidWindow_DoesNotCancel()
    {
        using var timeoutCts = new CancellationTokenSource();
        var startsLate = new TaskCompletionSource();
        _ = Task.Run(async () => { await Task.Delay(20); startsLate.TrySetResult(); }); // audio arrives quickly

        // Deadline is a HUGE multiple of the ~20ms audio arrival (was 80ms — too tight: under parallel test
        // load the thread pool can slip the 20ms Task.Delay past 80ms, firing the watchdog and flaking this
        // test ~1-in-6 runs). The watchdog returns the INSTANT audio arrives, so this still completes in ~20ms;
        // the 5s deadline only proves "audio within the window is not cancelled" and never actually fires.
        await ElevenLabsStreamingService.WatchFirstAudioAsync(startsLate.Task, timeoutCts, timeoutMs: 5000, CancellationToken.None);

        Assert.False(timeoutCts.IsCancellationRequested, "audio that arrives within the window must not be cancelled");
    }

    [Fact]
    public async Task BargeInBeforeWindow_BowsOut_WithoutCancellingTheTimeout()
    {
        using var timeoutCts = new CancellationTokenSource();
        using var session = new CancellationTokenSource();
        var neverStarts = new TaskCompletionSource();
        session.CancelAfter(20); // the user barged in (session token) before the watchdog's deadline

        await ElevenLabsStreamingService.WatchFirstAudioAsync(neverStarts.Task, timeoutCts, timeoutMs: 5000, session.Token);

        // The watchdog observed cancellation via its delay and returned WITHOUT firing its own timeout cancel —
        // the barge-in path owns the teardown.
        Assert.False(timeoutCts.IsCancellationRequested, "on barge-in the watchdog should bow out, not fire its own cancel");
    }

    [Fact]
    public async Task FiresPromptly_NotAfterTheFull60sBudget()
    {
        using var timeoutCts = new CancellationTokenSource();
        var neverStarts = new TaskCompletionSource();

        var sw = Stopwatch.StartNew();
        await ElevenLabsStreamingService.WatchFirstAudioAsync(neverStarts.Task, timeoutCts, timeoutMs: 50, CancellationToken.None);
        sw.Stop();

        Assert.True(timeoutCts.IsCancellationRequested);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"watchdog took {sw.ElapsedMilliseconds}ms — it must fire at ~the window, not linger");
    }
}
