using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Tests the proactive daily-briefing engine's decision loop (previously untested). Drives
/// <see cref="ProactiveService.TickAsync"/> directly with an injected clock + persist seam (no 20s startup delay,
/// no 60s cadence, no disk), asserting the once-per-day / defer-and-retry / 2h-late-skip / quiet-hours-hold /
/// restart-does-not-refire / render-failure-does-not-mark-done behaviours. Fully offline, $0.
/// </summary>
public sealed class ProactiveServiceTests
{
    private sealed class Clock
    {
        public DateTime NowLocal;
        public Clock(DateTime start) => NowLocal = start;
    }

    /// <summary>A Local-kind instant so <c>ToUniversalTime()</c> inside the service is well-defined.</summary>
    private static DateTime Local(int y, int mo, int d, int h, int mi) =>
        new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Local);

    private static AppSettings Settings(string time = "08:00", int qs = 22, int qe = 7, string lastDate = "") =>
        new AppSettings
        {
            EnableProactive = true,
            ProactiveBriefingTime = time,
            ProactiveQuietStartHour = qs,
            ProactiveQuietEndHour = qe,
            ProactiveLastBriefingDate = lastDate,
        };

    // ── fires once, at the scheduled time (and not before) ──

    [Fact]
    public async Task FiresOnce_AtScheduledTime_NotBefore()
    {
        var s = Settings(time: "08:00");
        var clock = new Clock(Local(2026, 7, 7, 7, 59));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();                 // 07:59 — not time yet
        Assert.Equal(0, fires);

        clock.NowLocal = Local(2026, 7, 7, 8, 0);
        await svc.TickAsync();                 // 08:00 — fires
        Assert.Equal(1, fires);
    }

    // ── one briefing per day (a later tick the same day does not re-fire) ──

    [Fact]
    public async Task DoesNotRefire_LaterSameDay()
    {
        var s = Settings(time: "08:00");
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();
        clock.NowLocal = Local(2026, 7, 7, 9, 30);
        await svc.TickAsync();

        Assert.Equal(1, fires);
    }

    // ── deferred when busy: fire returns false → not marked done → next tick retries and succeeds ──

    [Fact]
    public async Task DeferredWhenBusy_RetriesNextTick()
    {
        var s = Settings(time: "08:00");
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        var results = new Queue<bool>(new[] { false, true });
        int attempts = 0;
        var svc = new ProactiveService(s, _ => { attempts++; return Task.FromResult(results.Dequeue()); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();                 // busy → deferred
        Assert.Equal(1, attempts);
        Assert.Equal("", s.ProactiveLastBriefingDate);

        clock.NowLocal = Local(2026, 7, 7, 8, 1);
        await svc.TickAsync();                 // now free → fires
        Assert.Equal(2, attempts);
        Assert.Equal("2026-07-07", s.ProactiveLastBriefingDate);
    }

    // ── started >2h late → skip today (never fire a stale briefing), and stay skipped ──

    [Fact]
    public async Task StartedMoreThanTwoHoursLate_SkipsToday()
    {
        var s = Settings(time: "08:00");
        var clock = new Clock(Local(2026, 7, 7, 10, 30)); // 2.5h after 08:00
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();
        clock.NowLocal = Local(2026, 7, 7, 10, 31);
        await svc.TickAsync();

        Assert.Equal(0, fires);                // never fired a stale briefing
    }

    // ── requested time inside quiet hours → held (does not fire) ──

    [Fact]
    public async Task InsideQuietHours_HeldNotFired()
    {
        var s = Settings(time: "03:00", qs: 22, qe: 7); // 3am is inside 22:00-07:00
        var clock = new Clock(Local(2026, 7, 7, 3, 0));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();                 // quiet hours → held
        Assert.Equal(0, fires);
        Assert.Equal("", s.ProactiveLastBriefingDate); // not marked — free to retry when quiet ends

        clock.NowLocal = Local(2026, 7, 7, 6, 0);
        await svc.TickAsync();                 // still quiet
        Assert.Equal(0, fires);
    }

    // ── restart within the late-window does not re-fire: the persisted date is restored in the ctor ──

    [Fact]
    public async Task RestartWithinDay_DoesNotRefire_ViaPersistedDate()
    {
        var s = Settings(time: "08:00", lastDate: "2026-07-07"); // already fired today, then app restarted
        var clock = new Clock(Local(2026, 7, 7, 8, 30));         // still inside the 2h window
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.Equal(0, fires); // the restored last-fired date suppresses today's re-fire
    }

    // ── a fresh day after a persisted fire DOES fire again ──

    [Fact]
    public async Task NextDay_FiresAgain_AfterPersistedFire()
    {
        var s = Settings(time: "08:00", lastDate: "2026-07-07");
        var clock = new Clock(Local(2026, 7, 8, 8, 0)); // the next day
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.Equal(1, fires);
        Assert.Equal("2026-07-08", s.ProactiveLastBriefingDate);
    }

    // ── render failure (fire returns false) never marks the day done → retries every tick ──

    [Fact]
    public async Task RenderFailure_NeverMarksDayDone_AndRetries()
    {
        var s = Settings(time: "08:00");
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        int attempts = 0;
        var svc = new ProactiveService(s, _ => { attempts++; return Task.FromResult(false); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();
        clock.NowLocal = Local(2026, 7, 7, 8, 1);
        await svc.TickAsync();
        clock.NowLocal = Local(2026, 7, 7, 8, 2);
        await svc.TickAsync();

        Assert.Equal(3, attempts);                       // retried on every tick
        Assert.Equal("", s.ProactiveLastBriefingDate);   // never marked done
    }

    // ── a successful fire persists today's date exactly once ──

    [Fact]
    public async Task SuccessfulFire_PersistsTodaysDateOnce()
    {
        var s = Settings(time: "08:00");
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        int persistCalls = 0;
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => persistCalls++);

        await svc.TickAsync();

        Assert.Equal(1, persistCalls);
        Assert.Equal("2026-07-07", s.ProactiveLastBriefingDate);
    }

    // ── disabled master switch: never fires ──

    [Fact]
    public async Task Disabled_NeverFires()
    {
        var s = Settings(time: "08:00");
        s.EnableProactive = false;
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.Equal(0, fires);
    }

    // ── consent gate (workstream C3a): pending notice blocks the FIRST briefing entirely ──

    [Fact]
    public async Task ConsentNoticePending_BlocksFirstBriefing()
    {
        var s = Settings(time: "08:00");
        s.ProactiveConsentNoticePending = true; // the one-time notice has not shown yet
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.Equal(0, fires);
    }

    [Fact]
    public async Task ConsentNoticeCleared_AllowsBriefing()
    {
        var s = Settings(time: "08:00");
        s.ProactiveConsentNoticePending = false; // notice was shown (App.xaml.cs already cleared it)
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.Equal(1, fires);
    }

    // ── the FIRST-EVER successful fire tells the caller to mention the mute tip; later fires don't ──

    [Fact]
    public async Task FirstEverFire_PassesTrueToCaller()
    {
        var s = Settings(time: "08:00");
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        bool? seenFirst = null;
        var svc = new ProactiveService(s, first => { seenFirst = first; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.True(seenFirst);
    }

    [Fact]
    public async Task SubsequentFire_PassesFalseToCaller()
    {
        var s = Settings(time: "08:00", lastDate: "2026-07-06"); // already fired once, yesterday
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        bool? seenFirst = null;
        var svc = new ProactiveService(s, first => { seenFirst = first; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.False(seenFirst);
    }

    // ── hard daily budget (default 6/day): a 7th surface today is blocked; red-then-green against ProactivePolicy ──

    [Fact]
    public async Task DailyBudget_BlocksFire_WhenAlreadyAtCap()
    {
        var s = Settings(time: "08:00");
        s.ProactiveSurfaceCountDate = "2026-07-07";
        s.ProactiveSurfaceCountToday = 6; // already at the default daily cap
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.Equal(0, fires);
    }

    [Fact]
    public async Task DailyBudget_AllowsFire_UnderCap()
    {
        var s = Settings(time: "08:00");
        s.ProactiveSurfaceCountDate = "2026-07-07";
        s.ProactiveSurfaceCountToday = 5; // one under the default cap of 6
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.Equal(1, fires);
        Assert.Equal(6, s.ProactiveSurfaceCountToday); // advanced by the successful fire
    }

    // ── the persisted daily-budget counter resets at local midnight (a fresh calendar date) ──

    [Fact]
    public async Task DailyBudgetCounter_ResetsAtLocalMidnight()
    {
        var s = Settings(time: "08:00");
        s.ProactiveSurfaceCountDate = "2026-07-06";
        s.ProactiveSurfaceCountToday = 6; // yesterday's count, at the cap
        var clock = new Clock(Local(2026, 7, 7, 8, 0)); // a NEW day
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.Equal("2026-07-07", s.ProactiveSurfaceCountDate);
        Assert.Equal(1, s.ProactiveSurfaceCountToday); // reset to 0, then advanced by today's successful fire
    }

    /// <summary>
    /// FINDING 3 (MAJOR): the counter reset used to run INSIDE MaybeMorningBriefingAsync, AFTER the
    /// EnableProactive gate in TickAsync — so with the master briefing toggle OFF, the reset never ran at all.
    /// Watcher trips and away-recap peeks share this SAME counter and fire even when EnableProactive is false,
    /// so they accumulated forever and permanently silenced themselves once the count crossed the daily budget.
    /// The reset must run UNCONDITIONALLY, regardless of EnableProactive. Red-then-green: gating
    /// ResetDailyCounterIfDateRolledOver() back behind "if (_settings.EnableProactive)" makes this fail again.
    /// </summary>
    [Fact]
    public async Task DailyBudgetCounter_ResetsAtLocalMidnight_EvenWhenProactiveDisabled()
    {
        var s = Settings(time: "08:00");
        s.EnableProactive = false; // watcher trips / away-recap peeks fire regardless of this toggle
        s.ProactiveSurfaceCountDate = "2026-07-06";
        s.ProactiveSurfaceCountToday = 6; // yesterday's count, at the cap (would permanently silence without the reset)
        var clock = new Clock(Local(2026, 7, 7, 8, 0)); // a NEW day
        var svc = new ProactiveService(s, _ => Task.FromResult(true),
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.Equal("2026-07-07", s.ProactiveSurfaceCountDate);
        Assert.Equal(0, s.ProactiveSurfaceCountToday); // reset — the briefing itself never fires (disabled)
    }

    // ── category mute holds the briefing until it expires ──

    [Fact]
    public async Task MutedCategory_HoldsBriefing()
    {
        var s = Settings(time: "08:00");
        s.ProactiveMutedCategoriesJson = ProactiveService.MuteCategory(
            "", ProactiveService.BriefingCategory, days: 7, Local(2026, 7, 7, 0, 0).ToUniversalTime());
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.Equal(0, fires);
    }

    [Fact]
    public async Task ExpiredMute_AllowsBriefing()
    {
        var s = Settings(time: "08:00");
        s.ProactiveMutedCategoriesJson = ProactiveService.MuteCategory(
            "", ProactiveService.BriefingCategory, days: 1, Local(2026, 7, 1, 0, 0).ToUniversalTime()); // long past
        var clock = new Clock(Local(2026, 7, 7, 8, 0));
        int fires = 0;
        var svc = new ProactiveService(s, _ => { fires++; return Task.FromResult(true); },
            nowLocal: () => clock.NowLocal, persist: () => { });

        await svc.TickAsync();

        Assert.Equal(1, fires);
    }
}

/// <summary>Pure tests for the per-category mute map ("mute this type for a week") — round-trip + self-pruning expiry.</summary>
public sealed class ProactiveServiceMuteMapTests
{
    private static readonly DateTime Now = new(2026, 7, 7, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void MuteCategory_RoundTrips()
    {
        string json = ProactiveService.MuteCategory("", "Briefing", days: 7, Now);

        var map = ProactiveService.ParseMutedCategories(json);

        Assert.True(map.TryGetValue("Briefing", out var until));
        Assert.Equal(Now.AddDays(7), until);
    }

    [Fact]
    public void MuteCategory_ZeroOrNegativeDays_ClampsToOneDay()
    {
        string json = ProactiveService.MuteCategory("", "Briefing", days: 0, Now);
        Assert.Equal(Now.AddDays(1), ProactiveService.ParseMutedCategories(json)["Briefing"]);

        json = ProactiveService.MuteCategory("", "Briefing", days: -3, Now);
        Assert.Equal(Now.AddDays(1), ProactiveService.ParseMutedCategories(json)["Briefing"]);
    }

    [Fact]
    public void MuteCategory_PrunesAlreadyExpiredEntries()
    {
        string seeded = ProactiveService.SerializeMutedCategories(new Dictionary<string, DateTime>
        {
            ["Old"] = Now.AddDays(-30), // long expired
        });

        string json = ProactiveService.MuteCategory(seeded, "Briefing", days: 7, Now);
        var map = ProactiveService.ParseMutedCategories(json);

        Assert.False(map.ContainsKey("Old"));
        Assert.True(map.ContainsKey("Briefing"));
    }

    [Fact]
    public void MuteCategory_KeepsStillActiveEntriesFromOtherCategories()
    {
        string seeded = ProactiveService.MuteCategory("", "Weather", days: 7, Now);

        string json = ProactiveService.MuteCategory(seeded, "Briefing", days: 3, Now);
        var map = ProactiveService.ParseMutedCategories(json);

        Assert.Equal(2, map.Count);
        Assert.True(map.ContainsKey("Weather"));
        Assert.True(map.ContainsKey("Briefing"));
    }

    [Fact]
    public void ParseMutedCategories_EmptyOrNull_ReturnsEmptyMap()
    {
        Assert.Empty(ProactiveService.ParseMutedCategories(""));
        Assert.Empty(ProactiveService.ParseMutedCategories(null));
    }

    [Fact]
    public void ParseMutedCategories_CorruptJson_FailsOpenToEmptyMap()
    {
        Assert.Empty(ProactiveService.ParseMutedCategories("not json"));
    }
}
