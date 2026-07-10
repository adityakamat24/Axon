using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers workstream W9's context-gate wiring into <see cref="ProactiveService"/> — threaded alongside every
/// <see cref="ProactivePolicy.Decide"/> call site (briefing + meeting-soon; watcher-trip + meeting-recap are
/// wired directly in App.xaml.cs, see the W9 merge notes). Mirrors <see cref="ProactiveServiceTests"/> /
/// <see cref="ProactiveMeetingSoonTests"/>'s harness (injected clock, no disk, no 20s/60s real delays) but
/// exercises the NEW <c>contextGate</c> constructor parameter exclusively. Fully offline, $0.
/// </summary>
public sealed class ProactiveServiceContextGateTests
{
    private sealed class Clock
    {
        public DateTime NowLocal;
        public Clock(DateTime start) => NowLocal = start;
    }

    private static DateTime Local(int y, int mo, int d, int h, int mi) =>
        new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Local);

    private static AppSettings BriefingSettings(string time = "08:00") => new AppSettings
    {
        EnableProactive = true,
        ProactiveBriefingTime = time,
        ProactiveQuietStartHour = 22,
        ProactiveQuietEndHour = 7,
    };

    // ── default (unwired) contextGate is an inert pass-through — never blocks, regardless of the REAL machine's
    // actual lock/DND/fullscreen/idle state (this is what keeps ProactiveServiceTests/ProactiveMeetingSoonTests,
    // which never pass contextGate, deterministic) ──

    [Fact]
    public async Task Default_UnwiredContextGate_NeverBlocksBriefing()
    {
        var s = BriefingSettings();
        var clock = new Clock(Local(2026, 7, 9, 8, 0));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { }); // no contextGate passed

        await svc.TickAsync();

        Assert.Equal(1, fires);
    }

    // ── briefing: a blocking context decision defers exactly like a taste-gate miss (not marked done, retries) ──

    [Fact]
    public async Task ContextGateBlocks_Briefing_HeldNotFired_AndNotMarkedDone()
    {
        var s = BriefingSettings();
        var clock = new Clock(Local(2026, 7, 9, 8, 0));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { },
            contextGate: () => new ProactiveDecision(false, "session locked"));

        await svc.TickAsync();

        Assert.Equal(0, fires);
        Assert.Equal("", s.ProactiveLastBriefingDate); // free to retry once the context clears
    }

    [Fact]
    public async Task ContextGateClearsLater_Briefing_FiresOnRetry()
    {
        var s = BriefingSettings();
        var clock = new Clock(Local(2026, 7, 9, 8, 0));
        bool locked = true;
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { },
            contextGate: () => locked ? new ProactiveDecision(false, "session locked") : new ProactiveDecision(true, "ok"));

        await svc.TickAsync(); // still locked
        Assert.Equal(0, fires);

        locked = false;
        clock.NowLocal = Local(2026, 7, 9, 8, 1); // still inside the 2h late-skip window
        await svc.TickAsync();

        Assert.Equal(1, fires);
        Assert.Equal("2026-07-09", s.ProactiveLastBriefingDate);
    }

    [Fact]
    public async Task ContextGateBlocks_TastGateStillEvaluatedFirst_QuietHoursReasonNeverReachesContextGate()
    {
        // Inside quiet hours (22-7, and 3am is inside it) — ProactivePolicy.Decide should hold it BEFORE the
        // context gate is even consulted, so a context gate that would ALSO block is simply never called.
        var s = BriefingSettings(time: "03:00");
        var clock = new Clock(Local(2026, 7, 9, 3, 0));
        int fires = 0;
        bool contextGateCalled = false;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { },
            contextGate: () => { contextGateCalled = true; return new ProactiveDecision(false, "session locked"); });

        await svc.TickAsync();

        Assert.Equal(0, fires);
        Assert.False(contextGateCalled); // ProactivePolicy already held it — short-circuited before the context gate
    }

    // ── meeting-soon: same wiring, same defer-and-retry semantics ──────────────────────────────────────────

    private static AppSettings MeetingSoonSettings(int leadMinutes = 15) => new AppSettings
    {
        EnableProactive = true,
        ProactiveBriefingTime = "", // keep the unrelated briefing rule off
        ProactiveMeetingLeadMinutes = leadMinutes,
        ProactiveQuietStartHour = 22,
        ProactiveQuietEndHour = 7,
    };

    [Fact]
    public async Task Default_UnwiredContextGate_NeverBlocksMeetingSoon()
    {
        var s = MeetingSoonSettings();
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        var candidate = new MeetingSoonCandidate("evt-1", "Standup", clock.NowLocal.ToUniversalTime().AddMinutes(10));
        var fired = new List<string>();
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { },
            pollMeetingSoon: () => Task.FromResult<MeetingSoonCandidate?>(candidate),
            fireMeetingSoon: title => { fired.Add(title); return Task.FromResult(true); });

        await svc.TickAsync();

        Assert.Equal(new[] { "Standup" }, fired);
    }

    [Fact]
    public async Task ContextGateBlocks_MeetingSoon_HeldNotFired()
    {
        var s = MeetingSoonSettings();
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        var candidate = new MeetingSoonCandidate("evt-1", "Standup", clock.NowLocal.ToUniversalTime().AddMinutes(10));
        var fired = new List<string>();
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { },
            pollMeetingSoon: () => Task.FromResult<MeetingSoonCandidate?>(candidate),
            fireMeetingSoon: title => { fired.Add(title); return Task.FromResult(true); },
            contextGate: () => new ProactiveDecision(false, "fullscreen / presentation"));

        await svc.TickAsync();

        Assert.Empty(fired);
    }

    [Fact]
    public async Task ContextGateClearsLater_MeetingSoon_FiresOnRetry_StillInLeadWindow()
    {
        var s = MeetingSoonSettings();
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        var candidate = new MeetingSoonCandidate("evt-1", "Standup", clock.NowLocal.ToUniversalTime().AddMinutes(10));
        bool busy = true;
        var fired = new List<string>();
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { },
            pollMeetingSoon: () => Task.FromResult<MeetingSoonCandidate?>(candidate),
            fireMeetingSoon: title => { fired.Add(title); return Task.FromResult(true); },
            contextGate: () => busy ? new ProactiveDecision(false, "fullscreen / presentation") : new ProactiveDecision(true, "ok"));

        await svc.TickAsync();
        Assert.Empty(fired);

        busy = false;
        clock.NowLocal = Local(2026, 7, 9, 9, 1); // still inside the lead window
        await svc.TickAsync();

        Assert.Equal(new[] { "Standup" }, fired);
    }
}
