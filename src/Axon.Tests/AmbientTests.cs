using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the ambient-presence primitives: <see cref="AmbientLog"/> (the thread-safe in-session ring of missed
/// events) and <see cref="AmbientStatus"/> (the PURE composers for the island's welcome-back peek and the
/// next-turn away-recap). Silence is the contract's default: empty event sets compose to null (no peek, no
/// context block) — presence is the exception.
/// </summary>
public sealed class AmbientTests
{
    [Fact]
    public void Log_RoundTrips_AndFiltersBySince()
    {
        var log = new AmbientLog();
        var before = DateTime.UtcNow.AddSeconds(-1);
        log.Add("build 'x' finished");
        log.Add("reminder fired: stretch");

        var all = log.Since(before);
        Assert.Equal(2, all.Count);
        Assert.Equal("build 'x' finished", all[0].Text);    // oldest first
        Assert.Empty(log.Since(DateTime.UtcNow.AddMinutes(5))); // nothing after a future cutoff
    }

    [Fact]
    public void Log_IgnoresBlanks_AndCapsAtCapacity()
    {
        var log = new AmbientLog();
        log.Add("");
        log.Add("   ");
        for (int i = 0; i < AmbientLog.Capacity + 10; i++)
            log.Add($"event {i}");

        var all = log.Since(DateTime.MinValue);
        Assert.Equal(AmbientLog.Capacity, all.Count);
        Assert.Equal("event 10", all[0].Text); // the oldest 10 rolled off
    }

    [Fact]
    public void ComposeGreeting_NullWhenQuiet_JoinsAndCapsWhenBusy()
    {
        Assert.Null(AmbientStatus.ComposeGreeting([]));

        var two = new[] { (DateTime.UtcNow, "build finished"), (DateTime.UtcNow, "reminder fired: stretch") };
        Assert.Equal("While you were away: build finished · reminder fired: stretch",
            AmbientStatus.ComposeGreeting(two));

        var five = Enumerable.Range(1, 5).Select(i => (DateTime.UtcNow, $"e{i}")).ToArray();
        string? s = AmbientStatus.ComposeGreeting(five);
        Assert.Contains("e1 · e2 · e3", s);
        Assert.Contains("(+2 more)", s);
        Assert.DoesNotContain("e4", s);
    }

    [Fact]
    public void ComposeRecap_NullWhenQuiet_CarriesDurationAndEvents()
    {
        Assert.Null(AmbientStatus.ComposeRecap(TimeSpan.FromMinutes(30), []));

        var events = new[] { (DateTime.UtcNow, "build 'teleprompter' finished") };
        string? recap = AmbientStatus.ComposeRecap(TimeSpan.FromMinutes(42), events);
        Assert.NotNull(recap);
        Assert.Contains("~42 min", recap);
        Assert.Contains("build 'teleprompter' finished", recap);

        string? hours = AmbientStatus.ComposeRecap(TimeSpan.FromMinutes(95), events);
        Assert.Contains("~1h 35m", hours);
    }

    [Fact]
    public void StateToMode_Status_TakesIdleSlot_LosesToOptionsAndActiveStates()
    {
        // Status shows at idle, even over a running build / timer / now-playing (it's the freshest info).
        Assert.Equal(IslandMode.Status, IslandLogic.StateToMode(
            AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false,
            hasTimer: true, hasBuild: true, hasStatus: true));

        // A pending choice outranks it.
        Assert.Equal(IslandMode.Options, IslandLogic.StateToMode(
            AppState.Idle, false, false, hasOptions: true, hasStatus: true));

        // Active states and confirm outrank it.
        Assert.Equal(IslandMode.Thinking, IslandLogic.StateToMode(
            AppState.Processing, false, false, hasStatus: true));
        Assert.Equal(IslandMode.Confirm, IslandLogic.StateToMode(
            AppState.Idle, false, hasPendingConfirm: true, hasStatus: true));

        // And without it, the fold is unchanged (build wins the idle slot as before).
        Assert.Equal(IslandMode.Building, IslandLogic.StateToMode(
            AppState.Idle, false, false, hasBuild: true, hasStatus: false));
    }
}
