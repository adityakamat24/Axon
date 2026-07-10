using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="ProactiveContextGate"/> (workstream W9 — "never interrupts DND/fullscreen/locked/active-
/// user"): the pure <see cref="ProactiveContextGate.Decide"/> matrix (locked / focus-assist / fullscreen /
/// recent-input / all-clear, and each check's own on/off switch), <see cref="ProactiveContextGate.Combine"/>,
/// and a light smoke check that the LIVE OS reads never throw (their exact return value is environment-
/// dependent — see <see cref="ProactivePolicyTests"/> for the sibling taste-gate matrix this complements).
/// Fully offline, $0.
/// </summary>
public sealed class ProactiveContextGateTests
{
    // A fully "clear" baseline: unlocked, no DND, no fullscreen, plenty idle.
    private static ProactiveDecision DecideClear(
        bool suppressWhileLocked = true, bool isLocked = false,
        bool respectFocusAssist = true, bool focusAssistBusy = false,
        bool respectFullscreen = true, bool fullscreenBusy = false,
        double idleSeconds = 999, int minIdleSeconds = 20) =>
        ProactiveContextGate.Decide(
            suppressWhileLocked, isLocked,
            respectFocusAssist, focusAssistBusy,
            respectFullscreen, fullscreenBusy,
            idleSeconds, minIdleSeconds);

    [Fact]
    public void AllClear_Surfaces()
    {
        var d = DecideClear();
        Assert.True(d.Surface);
    }

    // ── locked ───────────────────────────────────────────────────────────────

    [Fact]
    public void Locked_WithSuppressOn_Blocks()
    {
        var d = DecideClear(isLocked: true);
        Assert.False(d.Surface);
        Assert.Equal("session locked", d.Reason);
    }

    [Fact]
    public void Locked_WithSuppressOff_Surfaces()
    {
        var d = DecideClear(suppressWhileLocked: false, isLocked: true);
        Assert.True(d.Surface);
    }

    // ── focus assist / DND ──────────────────────────────────────────────────

    [Fact]
    public void FocusAssistBusy_WithRespectOn_Blocks()
    {
        var d = DecideClear(focusAssistBusy: true);
        Assert.False(d.Surface);
        Assert.Equal("focus assist / do not disturb", d.Reason);
    }

    [Fact]
    public void FocusAssistBusy_WithRespectOff_Surfaces()
    {
        var d = DecideClear(respectFocusAssist: false, focusAssistBusy: true);
        Assert.True(d.Surface);
    }

    // ── fullscreen / presentation ───────────────────────────────────────────

    [Fact]
    public void FullscreenBusy_WithRespectOn_Blocks()
    {
        var d = DecideClear(fullscreenBusy: true);
        Assert.False(d.Surface);
        Assert.Equal("fullscreen / presentation", d.Reason);
    }

    [Fact]
    public void FullscreenBusy_WithRespectOff_Surfaces()
    {
        var d = DecideClear(respectFullscreen: false, fullscreenBusy: true);
        Assert.True(d.Surface);
    }

    // ── recent input (idle threshold) ───────────────────────────────────────

    [Fact]
    public void RecentInput_BelowThreshold_Blocks()
    {
        var d = DecideClear(idleSeconds: 5, minIdleSeconds: 20);
        Assert.False(d.Surface);
        Assert.Equal("user active", d.Reason);
    }

    [Fact]
    public void IdleAtExactlyThreshold_Surfaces()
    {
        var d = DecideClear(idleSeconds: 20, minIdleSeconds: 20);
        Assert.True(d.Surface); // < is strict, so == threshold passes
    }

    [Fact]
    public void MinIdleSecondsZero_DisablesRecentInputCheck()
    {
        var d = DecideClear(idleSeconds: 0, minIdleSeconds: 0);
        Assert.True(d.Surface);
    }

    [Fact]
    public void MinIdleSecondsNegative_DisablesRecentInputCheck()
    {
        var d = DecideClear(idleSeconds: 0, minIdleSeconds: -5);
        Assert.True(d.Surface);
    }

    // ── first-blocking-reason-wins order: locked > focus-assist > fullscreen > idle ──

    [Fact]
    public void MultipleReasons_LockedReportedFirst()
    {
        var d = DecideClear(isLocked: true, focusAssistBusy: true, fullscreenBusy: true, idleSeconds: 0);
        Assert.Equal("session locked", d.Reason);
    }

    [Fact]
    public void MultipleReasons_FocusAssistReportedBeforeFullscreenAndIdle()
    {
        var d = DecideClear(focusAssistBusy: true, fullscreenBusy: true, idleSeconds: 0);
        Assert.Equal("focus assist / do not disturb", d.Reason);
    }

    // ── Combine ──────────────────────────────────────────────────────────────

    [Fact]
    public void Combine_BothSurface_Surfaces()
    {
        var result = ProactiveContextGate.Combine(new ProactiveDecision(true, "ok"), new ProactiveDecision(true, "ok"));
        Assert.True(result.Surface);
    }

    [Fact]
    public void Combine_PolicyBlocks_PolicyReasonWins()
    {
        var policy = new ProactiveDecision(false, "quiet hours");
        var context = new ProactiveDecision(true, "ok");
        var result = ProactiveContextGate.Combine(policy, context);
        Assert.False(result.Surface);
        Assert.Equal("quiet hours", result.Reason);
    }

    [Fact]
    public void Combine_ContextBlocks_ContextReasonWins()
    {
        var policy = new ProactiveDecision(true, "ok");
        var context = new ProactiveDecision(false, "session locked");
        var result = ProactiveContextGate.Combine(policy, context);
        Assert.False(result.Surface);
        Assert.Equal("session locked", result.Reason);
    }

    [Fact]
    public void Combine_BothBlock_PolicyReasonWins()
    {
        var policy = new ProactiveDecision(false, "quiet hours");
        var context = new ProactiveDecision(false, "session locked");
        var result = ProactiveContextGate.Combine(policy, context);
        Assert.False(result.Surface);
        Assert.Equal("quiet hours", result.Reason);
    }

    // ── Live OS reads: fail-open smoke (environment-dependent value; must never throw) ──

    [Fact]
    public void ReadNotificationState_NeverThrows()
    {
        var (focusAssistBusy, fullscreenBusy) = ProactiveContextGate.ReadNotificationState();
        Assert.True(focusAssistBusy || !focusAssistBusy); // tautology: the call completed without throwing
        Assert.True(fullscreenBusy || !fullscreenBusy);
    }

    [Fact]
    public void ReadIdleSeconds_NeverThrows_AndIsNonNegative()
    {
        double idle = ProactiveContextGate.ReadIdleSeconds();
        Assert.True(idle >= 0);
    }

    [Fact]
    public void DecideLive_NeverThrows()
    {
        var d = ProactiveContextGate.DecideLive(
            suppressWhileLocked: true, respectFocusAssist: true, respectFullscreen: true, minIdleSeconds: 20);
        Assert.NotNull(d.Reason);
    }

    // ── IsSessionLocked flag ─────────────────────────────────────────────────

    // NOTE: does not assert a specific default — xUnit may run other test classes' cases against this SAME
    // shared static in the same process (this is exactly why ProactiveService's default contextGate is an
    // inert pass-through rather than reading this flag live in tests; see ProactiveServiceContextGateTests).
    [Fact]
    public void IsSessionLocked_IsSettable_AndRestorable()
    {
        bool original = ProactiveContextGate.IsSessionLocked;
        try
        {
            ProactiveContextGate.IsSessionLocked = true;
            Assert.True(ProactiveContextGate.IsSessionLocked);
            ProactiveContextGate.IsSessionLocked = false;
            Assert.False(ProactiveContextGate.IsSessionLocked);
        }
        finally { ProactiveContextGate.IsSessionLocked = original; } // never leak state into other tests
    }
}
