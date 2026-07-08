using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="RelaunchGuard"/> — the pure crash-self-relaunch loop-guard decision used by
/// App.xaml.cs's AppDomain.UnhandledException handler. Pure/no I/O, so the marker-file timestamp is
/// simulated directly rather than touching disk.
/// </summary>
public sealed class RelaunchGuardTests
{
    [Fact]
    public void ShouldRelaunch_NoPriorMarker_Allows()
    {
        // First crash ever (or the marker file doesn't exist yet) — nothing to guard against.
        Assert.True(RelaunchGuard.ShouldRelaunch(lastRelaunch: null, now: DateTimeOffset.UtcNow));
    }

    [Fact]
    public void ShouldRelaunch_WithinFiveMinutesOfLastRelaunch_IsSuppressed()
    {
        var now = new DateTimeOffset(2026, 7, 7, 12, 0, 0, TimeSpan.Zero);
        var last = now - TimeSpan.FromMinutes(2); // 2 minutes ago — well inside the guard window

        Assert.False(RelaunchGuard.ShouldRelaunch(last, now));
    }

    [Fact]
    public void ShouldRelaunch_RightAtTheFiveMinuteBoundary_Allows()
    {
        var now = new DateTimeOffset(2026, 7, 7, 12, 0, 0, TimeSpan.Zero);
        var last = now - RelaunchGuard.MinInterval; // exactly the boundary

        Assert.True(RelaunchGuard.ShouldRelaunch(last, now));
    }

    [Fact]
    public void ShouldRelaunch_JustUnderTheFiveMinuteBoundary_IsSuppressed()
    {
        var now = new DateTimeOffset(2026, 7, 7, 12, 0, 0, TimeSpan.Zero);
        var last = now - RelaunchGuard.MinInterval + TimeSpan.FromSeconds(1);

        Assert.False(RelaunchGuard.ShouldRelaunch(last, now));
    }

    [Fact]
    public void ShouldRelaunch_AfterFiveMinutesHaveFullyElapsed_Allows()
    {
        var now = new DateTimeOffset(2026, 7, 7, 12, 10, 0, TimeSpan.Zero);
        var last = now - TimeSpan.FromMinutes(6); // well past the 5-minute guard

        Assert.True(RelaunchGuard.ShouldRelaunch(last, now));
    }

    [Fact]
    public void FiresOnceThenSuppressedThenAllowedAgain_FullSequence()
    {
        // Simulates the real usage pattern: first crash fires, an immediate second crash is suppressed,
        // and a third crash after the guard window elapses fires again.
        var t0 = new DateTimeOffset(2026, 7, 7, 9, 0, 0, TimeSpan.Zero);

        // Crash #1: no marker yet -> fires.
        Assert.True(RelaunchGuard.ShouldRelaunch(lastRelaunch: null, now: t0));
        var markerAfterFirstRelaunch = t0;

        // Crash #2, 30 seconds later: suppressed (well within the 5-minute window).
        var t1 = t0 + TimeSpan.FromSeconds(30);
        Assert.False(RelaunchGuard.ShouldRelaunch(markerAfterFirstRelaunch, t1));

        // Crash #3, 6 minutes after the first relaunch: allowed again.
        var t2 = t0 + TimeSpan.FromMinutes(6);
        Assert.True(RelaunchGuard.ShouldRelaunch(markerAfterFirstRelaunch, t2));
    }
}
