using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>Tests the pure proactive-nudge policy — the "never naggy" gates: on/off, quiet hours, dedup, rate-limit.</summary>
public sealed class ProactivePolicyTests
{
    [Theory]
    [InlineData(3, 1, 7, true)]    // 3am inside 1..7 quiet
    [InlineData(0, 1, 7, false)]   // midnight before the window
    [InlineData(7, 1, 7, false)]   // 7 is exclusive end
    [InlineData(23, 22, 7, true)]  // wraps midnight: 23 is inside 22..7
    [InlineData(3, 22, 7, true)]   // wraps: 3am inside 22..7
    [InlineData(12, 22, 7, false)] // wraps: noon is awake
    [InlineData(5, 5, 5, false)]   // start==end → no quiet window ever
    public void InQuietHours(int localHour, int start, int end, bool expected)
        => Assert.Equal(expected, ProactivePolicy.InQuietHours(localHour, start, end));

    private static readonly DateTime Now = new(2026, 7, 1, 9, 0, 0, DateTimeKind.Utc);

    private static ProactiveDecision Decide(
        bool enabled = true, int localHour = 9,
        DateTime? lastSame = null, IReadOnlyList<DateTime>? recent = null, int maxPerHour = 4)
        => ProactivePolicy.Decide(enabled, Now, localHour,
            quietStartHour: 22, quietEndHour: 7,
            lastSame, TimeSpan.FromHours(6),
            recent ?? System.Array.Empty<DateTime>(), maxPerHour);

    [Fact] public void Decide_Disabled_DoesNotSurface()
        => Assert.False(Decide(enabled: false).Surface);

    [Fact] public void Decide_QuietHours_DoesNotSurface()
        => Assert.False(Decide(localHour: 3).Surface);   // 3am inside 22..7

    [Fact] public void Decide_Dedup_SameCategoryRecently_DoesNotSurface()
        => Assert.False(Decide(lastSame: Now.AddMinutes(-30)).Surface); // within the 6h dedup window

    [Fact] public void Decide_Dedup_SameCategoryLongAgo_Surfaces()
        => Assert.True(Decide(lastSame: Now.AddHours(-8)).Surface);     // past the 6h window

    [Fact] public void Decide_RateLimited_TooManyRecent_DoesNotSurface()
    {
        var recent = new[] { Now.AddMinutes(-5), Now.AddMinutes(-15), Now.AddMinutes(-30), Now.AddMinutes(-50) };
        Assert.False(Decide(recent: recent, maxPerHour: 4).Surface);
    }

    [Fact] public void Decide_UnderRateLimit_Surfaces()
    {
        var recent = new[] { Now.AddMinutes(-5), Now.AddHours(-2) }; // only 1 in the last hour
        Assert.True(Decide(recent: recent, maxPerHour: 4).Surface);
    }

    [Fact] public void Decide_AllGatesPass_Surfaces()
        => Assert.True(Decide().Surface);

    // ── category mute (workstream C3a "mute this type for a week") ──

    [Fact] public void Decide_CategoryMuted_DoesNotSurface()
        => Assert.False(ProactivePolicy.Decide(
            enabled: true, Now, nowLocalHour: 9, quietStartHour: 22, quietEndHour: 7,
            lastSameCategoryUtc: null, dedupWindow: TimeSpan.FromHours(6),
            recentSurfacesUtc: System.Array.Empty<DateTime>(), maxPerHour: 4,
            mutedUntilUtc: Now.AddHours(1)).Surface); // muted until AFTER now

    [Fact] public void Decide_CategoryMuteExpired_Surfaces()
        => Assert.True(ProactivePolicy.Decide(
            enabled: true, Now, nowLocalHour: 9, quietStartHour: 22, quietEndHour: 7,
            lastSameCategoryUtc: null, dedupWindow: TimeSpan.FromHours(6),
            recentSurfacesUtc: System.Array.Empty<DateTime>(), maxPerHour: 4,
            mutedUntilUtc: Now.AddHours(-1)).Surface); // muted until BEFORE now — expired

    [Fact] public void Decide_NeverMuted_Surfaces()
        => Assert.True(ProactivePolicy.Decide(
            enabled: true, Now, nowLocalHour: 9, quietStartHour: 22, quietEndHour: 7,
            lastSameCategoryUtc: null, dedupWindow: TimeSpan.FromHours(6),
            recentSurfacesUtc: System.Array.Empty<DateTime>(), maxPerHour: 4,
            mutedUntilUtc: null).Surface);

    // ── hard daily budget (default 6/day) ──

    [Fact] public void Decide_DailyBudgetReached_DoesNotSurface()
        => Assert.False(ProactivePolicy.Decide(
            enabled: true, Now, nowLocalHour: 9, quietStartHour: 22, quietEndHour: 7,
            lastSameCategoryUtc: null, dedupWindow: TimeSpan.FromHours(6),
            recentSurfacesUtc: System.Array.Empty<DateTime>(), maxPerHour: 99,
            mutedUntilUtc: null, surfacesToday: 6, maxPerDay: 6).Surface); // the 7th surface — blocked

    [Fact] public void Decide_UnderDailyBudget_Surfaces()
        => Assert.True(ProactivePolicy.Decide(
            enabled: true, Now, nowLocalHour: 9, quietStartHour: 22, quietEndHour: 7,
            lastSameCategoryUtc: null, dedupWindow: TimeSpan.FromHours(6),
            recentSurfacesUtc: System.Array.Empty<DateTime>(), maxPerHour: 99,
            mutedUntilUtc: null, surfacesToday: 5, maxPerDay: 6).Surface);

    [Fact] public void Decide_DefaultDailyBudget_Is6_UnspecifiedCallSitesUnaffected()
        => Assert.True(Decide().Surface); // existing helper never passes surfacesToday/maxPerDay — must stay green

    // ── FINDING 4: AwayRecapPeekGate must never be gated on, or charge, the SHARED daily proactive budget ──

    /// <summary>
    /// Before the fix, the away-recap peek consulted the SAME shared _settings.ProactiveSurfaceCountToday
    /// counter watchers/the briefing use, and incremented it on every peek — burning a scarce daily-budget slot
    /// on a surface that's frequently overwritten within seconds by the ambient-on-open peek. This proves the
    /// dedicated gate surfaces the peek even when that shared counter would already be exhausted (it structurally
    /// cannot consult it — the method has no such parameter), while confirming the general-purpose
    /// ProactivePolicy.Decide WOULD have blocked the identical situation, which is exactly the bug this replaces.
    /// Red-then-green: temporarily wiring AwayRecapPeekGate.Decide to forward surfacesToday/maxPerDay into the
    /// underlying ProactivePolicy.Decide call reproduces the bug and fails this.
    /// </summary>
    [Fact]
    public void AwayRecapPeekGate_SurfacesEvenWhenTheSharedDailyBudgetIsExhausted()
    {
        // Sanity: the general-purpose policy, given the SAME inputs plus an exhausted shared budget
        // (as watchers/the briefing would report), correctly withholds.
        var viaSharedBudget = ProactivePolicy.Decide(
            enabled: true, Now, nowLocalHour: 9, quietStartHour: 22, quietEndHour: 7,
            lastSameCategoryUtc: null, dedupWindow: TimeSpan.FromMinutes(1),
            recentSurfacesUtc: Array.Empty<DateTime>(), maxPerHour: 2,
            mutedUntilUtc: null, surfacesToday: 6, maxPerDay: 6); // shared budget already spent by watchers/briefing
        Assert.False(viaSharedBudget.Surface);

        // The away-recap peek gate must surface regardless — it never sees that shared counter at all.
        var peekDecision = AwayRecapPeekGate.Decide(
            Now, nowLocalHour: 9, quietStartHour: 22, quietEndHour: 7,
            lastAwayRecapSurfaceUtc: null, recentAwayRecapSurfacesUtc: Array.Empty<DateTime>(), mutedUntilUtc: null);
        Assert.True(peekDecision.Surface);
    }

    [Fact] public void AwayRecapPeekGate_StillRespectsMute()
        => Assert.False(AwayRecapPeekGate.Decide(
            Now, nowLocalHour: 9, quietStartHour: 22, quietEndHour: 7,
            lastAwayRecapSurfaceUtc: null, recentAwayRecapSurfacesUtc: Array.Empty<DateTime>(),
            mutedUntilUtc: Now.AddHours(1)).Surface);

    [Fact] public void AwayRecapPeekGate_StillRespectsQuietHours()
        => Assert.False(AwayRecapPeekGate.Decide(
            Now, nowLocalHour: 3, quietStartHour: 22, quietEndHour: 7,
            lastAwayRecapSurfaceUtc: null, recentAwayRecapSurfacesUtc: Array.Empty<DateTime>(),
            mutedUntilUtc: null).Surface);

    [Fact] public void AwayRecapPeekGate_StillRespectsItsOwnHourlyRateLimit()
    {
        var recent = new[] { Now.AddMinutes(-5), Now.AddMinutes(-30) }; // 2 in the last hour == maxPerHour
        Assert.False(AwayRecapPeekGate.Decide(
            Now, nowLocalHour: 9, quietStartHour: 22, quietEndHour: 7,
            lastAwayRecapSurfaceUtc: null, recentAwayRecapSurfacesUtc: recent, mutedUntilUtc: null).Surface);
    }

    // The briefing-time parser the user hits with "brief me at 8" / "7:30am".
    [Theory]
    [InlineData("8", 8, 0)]
    [InlineData("08:00", 8, 0)]
    [InlineData("8am", 8, 0)]
    [InlineData("7:30", 7, 30)]
    [InlineData("7:30am", 7, 30)]
    [InlineData("9:15 pm", 21, 15)]
    [InlineData("18:45", 18, 45)]
    public void TryParseClock_ParsesCommonForms(string input, int hour, int minute)
    {
        Assert.True(Axon.SetBriefingScheduleTool.TryParseClock(input, out var t));
        Assert.Equal(hour, t.Hour);
        Assert.Equal(minute, t.Minute);
    }

    [Theory]
    [InlineData("banana")]
    [InlineData("")]
    public void TryParseClock_RejectsNonTimes(string input)
        => Assert.False(Axon.SetBriefingScheduleTool.TryParseClock(input, out _));
}
