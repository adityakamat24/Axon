using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers workstream W7's "meeting in N min" proactive rule (<see cref="ProactiveService.TickAsync"/> →
/// internal <c>MaybeMeetingSoonAsync</c>), driven with an injected clock + fake poll/fire delegates (no 20s
/// startup delay, no 60s cadence, no disk, no <see cref="IToolRegistry"/>) — mirrors
/// <c>ProactiveServiceTests</c>' harness for the morning briefing but exercises the NEW rule exclusively.
/// Asserts: fires once an event enters the lead window, never twice for the SAME event, fires again for a
/// DIFFERENT event once re-polled, the poll delegate is called at most once every 10 minutes, and the usual
/// taste gates (quiet hours, one-time consent notice) hold it — all fully OFFLINE.
/// </summary>
public sealed class ProactiveMeetingSoonTests
{
    private sealed class Clock
    {
        public DateTime NowLocal;
        public Clock(DateTime start) => NowLocal = start;
    }

    /// <summary>A Local-kind instant so <c>ToUniversalTime()</c> inside the service is well-defined.</summary>
    private static DateTime Local(int y, int mo, int d, int h, int mi) =>
        new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Local);

    // ProactiveBriefingTime = "" keeps the (unrelated) morning-briefing rule off so these tests exercise the
    // meeting-soon rule in isolation.
    private static AppSettings Settings(int leadMinutes = 15, int qs = 22, int qe = 7) => new AppSettings
    {
        EnableProactive = true,
        ProactiveBriefingTime = "",
        ProactiveMeetingLeadMinutes = leadMinutes,
        ProactiveQuietStartHour = qs,
        ProactiveQuietEndHour = qe,
    };

    [Fact]
    public async Task Fires_Once_WhenEventEntersTheLeadWindow_NotBefore_NotTwice()
    {
        var s = Settings(leadMinutes: 15);
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        var candidate = new MeetingSoonCandidate("evt-1", "Standup", clock.NowLocal.ToUniversalTime().AddMinutes(20));
        var fired = new List<string>();
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { },
            pollMeetingSoon: () => Task.FromResult<MeetingSoonCandidate?>(candidate),
            fireMeetingSoon: title => { fired.Add(title); return Task.FromResult(true); });

        await svc.TickAsync();                     // 20 min out — outside the 15-min lead window
        Assert.Empty(fired);

        clock.NowLocal = Local(2026, 7, 9, 9, 6);   // now 14 min out — inside the window
        await svc.TickAsync();
        Assert.Equal(new[] { "Standup" }, fired);

        clock.NowLocal = Local(2026, 7, 9, 9, 7);   // still inside the window, same event
        await svc.TickAsync();
        Assert.Single(fired);                        // never fires twice for the same event
    }

    [Fact]
    public async Task DoesNotFire_WhenFarOutsideTheLeadWindow()
    {
        var s = Settings(leadMinutes: 15);
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        var candidate = new MeetingSoonCandidate("evt-1", "Standup", clock.NowLocal.ToUniversalTime().AddHours(2));
        var fired = new List<string>();
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { },
            pollMeetingSoon: () => Task.FromResult<MeetingSoonCandidate?>(candidate),
            fireMeetingSoon: title => { fired.Add(title); return Task.FromResult(true); });

        await svc.TickAsync();
        Assert.Empty(fired);
    }

    [Fact]
    public async Task DoesNotFire_ForAMeetingThatEndedAWhileAgo()
    {
        var s = Settings(leadMinutes: 15);
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        // Started 10 minutes ago — already well past the "-2 min" grace window.
        var candidate = new MeetingSoonCandidate("evt-1", "Standup", clock.NowLocal.ToUniversalTime().AddMinutes(-10));
        var fired = new List<string>();
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { },
            pollMeetingSoon: () => Task.FromResult<MeetingSoonCandidate?>(candidate),
            fireMeetingSoon: title => { fired.Add(title); return Task.FromResult(true); });

        await svc.TickAsync();
        Assert.Empty(fired);
    }

    [Fact]
    public async Task FiresAgain_ForADifferentEvent_OnceRePolled()
    {
        var s = Settings(leadMinutes: 15);
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        MeetingSoonCandidate current = new("evt-1", "Standup", clock.NowLocal.ToUniversalTime().AddMinutes(10));
        var fired = new List<string>();
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { },
            pollMeetingSoon: () => Task.FromResult<MeetingSoonCandidate?>(current),
            fireMeetingSoon: title => { fired.Add(title); return Task.FromResult(true); });

        await svc.TickAsync();
        Assert.Equal(new[] { "Standup" }, fired);

        // Move past the 10-min poll cache so the NEXT tick re-polls and picks up a different event.
        clock.NowLocal = clock.NowLocal.AddMinutes(11);
        current = new MeetingSoonCandidate("evt-2", "Retro", clock.NowLocal.ToUniversalTime().AddMinutes(10));
        await svc.TickAsync();
        Assert.Equal(new[] { "Standup", "Retro" }, fired);
    }

    [Fact]
    public async Task PollsAtMostOncePer10Minutes()
    {
        var s = Settings(leadMinutes: 15);
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        int pollCount = 0;
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { },
            pollMeetingSoon: () => { pollCount++; return Task.FromResult<MeetingSoonCandidate?>(null); },
            fireMeetingSoon: _ => Task.FromResult(true));

        await svc.TickAsync();                       // 9:00 — first ever poll
        clock.NowLocal = clock.NowLocal.AddMinutes(5);
        await svc.TickAsync();                       // 9:05 — cached, no re-poll
        clock.NowLocal = clock.NowLocal.AddMinutes(5);
        await svc.TickAsync();                       // 9:10 — 10 min since last poll → re-polls

        Assert.Equal(2, pollCount);
    }

    [Fact]
    public async Task Held_DuringQuietHours()
    {
        var s = Settings(leadMinutes: 15, qs: 8, qe: 18); // quiet window covers 9am
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        var candidate = new MeetingSoonCandidate("evt-1", "Standup", clock.NowLocal.ToUniversalTime().AddMinutes(10));
        var fired = new List<string>();
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { },
            pollMeetingSoon: () => Task.FromResult<MeetingSoonCandidate?>(candidate),
            fireMeetingSoon: title => { fired.Add(title); return Task.FromResult(true); });

        await svc.TickAsync();
        Assert.Empty(fired);
    }

    [Fact]
    public async Task Held_WhileConsentNoticePending()
    {
        var s = Settings(leadMinutes: 15);
        s.ProactiveConsentNoticePending = true;
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        var candidate = new MeetingSoonCandidate("evt-1", "Standup", clock.NowLocal.ToUniversalTime().AddMinutes(10));
        var fired = new List<string>();
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { },
            pollMeetingSoon: () => Task.FromResult<MeetingSoonCandidate?>(candidate),
            fireMeetingSoon: title => { fired.Add(title); return Task.FromResult(true); });

        await svc.TickAsync();
        Assert.Empty(fired);
    }

    [Fact]
    public async Task Default_NoDelegatesWired_NeverFiresOrThrows()
    {
        var s = Settings(leadMinutes: 15);
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        var svc = new ProactiveService(s, _ => Task.FromResult(true), nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync(); // no exception — defaults poll to "no calendar" and never fires
        clock.NowLocal = clock.NowLocal.AddMinutes(20);
        await svc.TickAsync();
    }

    [Fact]
    public async Task Retries_NextTick_WhenFireDelegateReturnsFalse()
    {
        var s = Settings(leadMinutes: 15);
        var clock = new Clock(Local(2026, 7, 9, 9, 0));
        var candidate = new MeetingSoonCandidate("evt-1", "Standup", clock.NowLocal.ToUniversalTime().AddMinutes(10));
        int attempts = 0;
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { },
            pollMeetingSoon: () => Task.FromResult<MeetingSoonCandidate?>(candidate),
            fireMeetingSoon: _ => { attempts++; return Task.FromResult(attempts >= 2); }); // fails once, then succeeds

        await svc.TickAsync(); // attempt 1 fails — not marked fired
        clock.NowLocal = clock.NowLocal.AddMinutes(1);
        await svc.TickAsync(); // attempt 2 succeeds

        Assert.Equal(2, attempts);
    }
}
