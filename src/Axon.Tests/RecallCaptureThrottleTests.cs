using Axon;
using Axon.Storage;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="RecallCaptureService"/>'s per-process minimum capture interval (workstream W3): the
/// "spinner-glyph churn" fix, where a terminal's animated title flipping between frames every few seconds
/// looked like a foreground-window CHANGE on every poll and wrote a near-duplicate row each time (149 of 202
/// rows in one real capture were exactly this). Distinct file from <see cref="RecallCaptureServiceTests"/>
/// (which already owns the ShouldCapture/IsExcluded/basic-poll-flow coverage) — new file per file-ownership
/// rules. Fully offline, fake clock.
/// </summary>
public sealed class RecallCaptureThrottleTests : IDisposable
{
    private readonly string _dir;
    private readonly AxonDatabase _db;
    private readonly RecallStore _store;

    public RecallCaptureThrottleTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "axon-recall-throttle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _db = new AxonDatabase(Path.Combine(_dir, "axon.db"));
        _store = new RecallStore(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class Harness
    {
        public bool Enabled = true;
        public string? Excluded = "";
        public int Days = 7;
        public (string? Process, string? Title) Fg = (null, null);
        public string VisibleText = "visible text";
        public DateTime Now = new(2026, 7, 8, 12, 0, 0, DateTimeKind.Utc);
    }

    // Text interval is set huge (an hour) so the same-window text-sampling path never fires and can't be
    // confused with the title-changed throttle path under test.
    private RecallCaptureService Build(Harness h, int minProcessCaptureIntervalSeconds) => new(
        _store,
        snapshot: () => h.Fg,
        readVisibleText: _ => Task.FromResult(h.VisibleText),
        isEnabled: () => h.Enabled,
        retentionDays: () => h.Days,
        excludedApps: () => h.Excluded,
        utcNow: () => h.Now,
        textIntervalSeconds: 3600,
        minProcessCaptureIntervalSeconds: minProcessCaptureIntervalSeconds);

    // ── Same-process rapid title churn (the spinner-glyph bug) ───────────────────────────────────────

    [Fact]
    public async Task SameProcess_FlickeringTitle_WithinThrottleWindow_CapturesOnlyOnce()
    {
        var h = new Harness { Fg = ("terminal", "run ⠋") };
        // 20s window comfortably covers the whole 15s (5 * 3s) churn burst below, so the throttle holds
        // for every poll in the loop regardless of exactly which title value each poll happens to see.
        var svc = Build(h, minProcessCaptureIntervalSeconds: 20);

        await svc.PollOnceAsync(); // first ever sighting — always captures
        Assert.Equal(1, await _store.CountAsync());

        // Simulate a 2-frame spinner animation ticking every ~3s, well inside the 20s throttle window.
        for (int i = 0; i < 5; i++)
        {
            h.Now = h.Now.AddSeconds(3);
            h.Fg = (h.Fg.Process, h.Fg.Title == "run ⠋" ? "run ⠌" : "run ⠋");
            await svc.PollOnceAsync();
        }

        // 5 * 3s = 15s of churn, all inside the 20s throttle window — still only 1 row.
        Assert.Equal(1, await _store.CountAsync());
    }

    [Fact]
    public async Task SameProcess_TitleChange_AfterThrottleWindowElapses_CapturesAgain()
    {
        var h = new Harness { Fg = ("terminal", "run ⠋") };
        var svc = Build(h, minProcessCaptureIntervalSeconds: 10);

        await svc.PollOnceAsync(); // row 1
        Assert.Equal(1, await _store.CountAsync());

        h.Now = h.Now.AddSeconds(5); // still inside the window
        h.Fg = ("terminal", "run ⠌");
        await svc.PollOnceAsync();
        Assert.Equal(1, await _store.CountAsync()); // throttled

        // A THIRD distinct title (never "run ⠋" again) — RecallStore's own consecutive-(process,title,text)
        // dedupe would otherwise swallow a revert back to row 1's exact title, which is not what this test
        // is isolating.
        h.Now = h.Now.AddSeconds(6); // total 11s since the last CAPTURE — window elapsed
        h.Fg = ("terminal", "run C");
        await svc.PollOnceAsync();
        Assert.Equal(2, await _store.CountAsync()); // captures again
    }

    [Fact]
    public async Task SameProcess_SameTitle_NeverThrottleTrigger_NoOpEitherWay()
    {
        // proc+title unchanged ⇒ "changed" is false regardless of the throttle — this is the ordinary
        // same-window path (RecallStore's own consecutive dedupe governs it, not the new throttle).
        var h = new Harness { Fg = ("chrome", "Inbox") };
        var svc = Build(h, minProcessCaptureIntervalSeconds: 10);

        await svc.PollOnceAsync();
        h.Now = h.Now.AddSeconds(1);
        await svc.PollOnceAsync();

        Assert.Equal(1, await _store.CountAsync());
    }

    // ── Genuine app switch is never throttled ────────────────────────────────────────────────────────

    [Fact]
    public async Task DifferentProcess_SwitchWithinThrottleWindow_CapturesImmediately()
    {
        var h = new Harness { Fg = ("terminal", "run ⠋") };
        var svc = Build(h, minProcessCaptureIntervalSeconds: 30); // large window

        await svc.PollOnceAsync(); // row 1 (terminal)
        Assert.Equal(1, await _store.CountAsync());

        h.Now = h.Now.AddSeconds(1); // WAY inside the 30s window
        h.Fg = ("chrome", "Inbox");
        await svc.PollOnceAsync(); // row 2 (chrome) — a real switch, never throttled

        Assert.Equal(2, await _store.CountAsync());
        var rows = await _store.SearchAsync(null, null, 30);
        Assert.Equal("chrome", rows[0].Process); // newest-first
        Assert.Equal("terminal", rows[1].Process);
    }

    [Fact]
    public async Task SwitchBackToOriginalProcess_AfterAnotherApp_IsItsOwnThrottleBucket()
    {
        var h = new Harness { Fg = ("terminal", "run A") };
        var svc = Build(h, minProcessCaptureIntervalSeconds: 10);

        await svc.PollOnceAsync(); // row 1: terminal
        h.Now = h.Now.AddSeconds(1);
        h.Fg = ("chrome", "Inbox");
        await svc.PollOnceAsync(); // row 2: chrome (genuine switch, not throttled)

        h.Now = h.Now.AddSeconds(1); // only 1s after chrome's capture, but a DIFFERENT process than chrome
        h.Fg = ("terminal", "run B");
        await svc.PollOnceAsync(); // row 3: terminal again — throttle key is per-process, chrome's timer doesn't apply

        Assert.Equal(3, await _store.CountAsync());
    }

    // ── Throttle default is positive and self-heals with a non-positive constructor arg ────────────────

    [Fact]
    public async Task NonPositiveIntervalArg_FallsBackToDefault_StillThrottles()
    {
        var h = new Harness { Fg = ("terminal", "run ⠋") };
        var svc = Build(h, minProcessCaptureIntervalSeconds: 0); // invalid — constructor clamps to the 15s default

        await svc.PollOnceAsync();
        h.Now = h.Now.AddSeconds(2);
        h.Fg = ("terminal", "run ⠌");
        await svc.PollOnceAsync();

        Assert.Equal(1, await _store.CountAsync()); // still throttled under the clamped default
        Assert.Equal(15, svc.MinProcessCaptureIntervalSeconds);
    }
}
