using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the away-recap BOARD composer (workstream C3b): the pure notability gate (30-min threshold, an
/// injectable TimeSpan rather than a real clock read), categorization by the existing ambient-log text
/// convention, per-category capping/overflow, and <see cref="AwayRecapGate"/>'s once-per-away-period throttle.
/// </summary>
public sealed class AwayRecapBoardTests
{
    private static (DateTime TsUtc, string Text) E(string text) => (DateTime.UtcNow, text);

    // ── notability gate (pure, injectable "clock" via a plain TimeSpan) ────────────────────────────────────

    [Fact]
    public void IsNotable_RequiresBothALongAbsenceAndAtLeastOneEvent()
    {
        Assert.False(AwayRecapBoard.IsNotable(TimeSpan.FromMinutes(5), eventCount: 3));   // busy but short absence
        Assert.False(AwayRecapBoard.IsNotable(TimeSpan.FromMinutes(45), eventCount: 0));  // long absence, nothing happened
        Assert.False(AwayRecapBoard.IsNotable(TimeSpan.FromMinutes(29), eventCount: 1));  // just under the threshold
        Assert.True(AwayRecapBoard.IsNotable(TimeSpan.FromMinutes(30), eventCount: 1));   // exactly at the threshold
        Assert.True(AwayRecapBoard.IsNotable(TimeSpan.FromHours(3), eventCount: 10));
        Assert.Equal(TimeSpan.FromMinutes(30), AwayRecapBoard.NotableThreshold);
    }

    // ── categorization (reads the SAME prefix convention App.xaml.cs's _ambient.Add call sites already use) ──

    [Theory]
    [InlineData("reminder fired: stretch", AwayRecapBoard.Category.Reminders)]
    [InlineData("REMINDER FIRED: stretch", AwayRecapBoard.Category.Reminders)] // case-insensitive
    [InlineData("build 'teleprompter' finished", AwayRecapBoard.Category.Builds)]
    [InlineData("build 'teleprompter' failed", AwayRecapBoard.Category.Builds)]
    [InlineData("update 1.2.3 downloaded — installs when you quit", AwayRecapBoard.Category.Updates)]
    [InlineData("obs64 started", AwayRecapBoard.Category.Watchers)]         // raw watcher-trip detail, no prefix
    [InlineData("battery is at 15%", AwayRecapBoard.Category.Watchers)]
    [InlineData("bitcoin is at 59000, below 60000", AwayRecapBoard.Category.Watchers)]
    [InlineData("", AwayRecapBoard.Category.Other)]
    [InlineData("   ", AwayRecapBoard.Category.Other)]
    public void Categorize_MatchesTheKnownPrefixes(string text, AwayRecapBoard.Category expected) =>
        Assert.Equal(expected, AwayRecapBoard.Categorize(text));

    // ── Compose: grouping, capping, overflow, and the "nothing accumulates ⇒ nothing shows" contract ─────────

    [Fact]
    public void Compose_ReturnsNull_WhenNotNotable()
    {
        Assert.Null(AwayRecapBoard.Compose(TimeSpan.FromMinutes(45), Array.Empty<(DateTime, string)>())); // empty
        Assert.Null(AwayRecapBoard.Compose(TimeSpan.FromMinutes(5), new[] { E("obs64 started") })); // too short
    }

    [Fact]
    public void Compose_GroupsByCategory_OldestFirst_OrderedWatchersRemindersBuildsUpdatesOther()
    {
        var events = new[]
        {
            E("obs64 started"),
            E("reminder fired: stretch"),
            E("build 'x' finished"),
            E("update 1.2.3 downloaded — installs when you quit"),
            E("battery is at 15%"),
        };

        var groups = AwayRecapBoard.Compose(TimeSpan.FromMinutes(30), events);
        Assert.NotNull(groups);
        Assert.Equal(
            new[] { AwayRecapBoard.Category.Watchers, AwayRecapBoard.Category.Reminders,
                     AwayRecapBoard.Category.Builds, AwayRecapBoard.Category.Updates },
            groups!.Select(g => g.Category));

        var watchers = groups.Single(g => g.Category == AwayRecapBoard.Category.Watchers);
        Assert.Equal(new[] { "obs64 started", "battery is at 15%" }, watchers.Items); // oldest-first, as passed in
        Assert.Equal(0, watchers.More);
    }

    [Fact]
    public void Compose_CapsPerCategory_WithAnAccurateOverflowCount()
    {
        var events = Enumerable.Range(1, AwayRecapBoard.MaxPerCategory + 3)
            .Select(i => E($"watcher trip {i}"))
            .ToArray();

        var groups = AwayRecapBoard.Compose(TimeSpan.FromHours(1), events);
        var only = Assert.Single(groups!);
        Assert.Equal(AwayRecapBoard.Category.Watchers, only.Category);
        Assert.Equal(AwayRecapBoard.MaxPerCategory, only.Items.Count);
        Assert.Equal("watcher trip 1", only.Items[0]); // kept the OLDEST, not the newest
        Assert.Equal(3, only.More);
    }

    // ── ComposePeekLine: the lightweight stand-in for the not-yet-wired tap-to-expand board ────────────────

    [Fact]
    public void ComposePeekLine_ReturnsNull_WhenNoGroups()
    {
        Assert.Null(AwayRecapBoard.ComposePeekLine(TimeSpan.FromMinutes(45), null));
        Assert.Null(AwayRecapBoard.ComposePeekLine(TimeSpan.FromMinutes(45), Array.Empty<AwayRecapBoard.CategoryGroup>()));
    }

    [Fact]
    public void ComposePeekLine_FormatsDurationAndCategoryCounts_Singular_And_Plural()
    {
        var groups = new[]
        {
            new AwayRecapBoard.CategoryGroup(AwayRecapBoard.Category.Watchers, new[] { "obs64 started", "battery is at 15%" }, More: 0),
            new AwayRecapBoard.CategoryGroup(AwayRecapBoard.Category.Reminders, new[] { "reminder fired: stretch" }, More: 0),
        };
        string? line = AwayRecapBoard.ComposePeekLine(TimeSpan.FromMinutes(32), groups);
        Assert.Equal("While you were away (32 min): 2 watchers, 1 reminder", line);
    }

    [Fact]
    public void ComposePeekLine_IncludesOverflowInTheCount_And_FormatsHoursForLongAbsences()
    {
        var groups = new[]
        {
            new AwayRecapBoard.CategoryGroup(AwayRecapBoard.Category.Builds,
                new[] { "build 'x' finished", "build 'y' finished" }, More: 3),
        };
        string? line = AwayRecapBoard.ComposePeekLine(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(15), groups);
        Assert.Equal("While you were away (2h 15m): 5 builds", line);
    }

    // ── AwayRecapGate: at-most-once-per-away-period throttle ──────────────────────────────────────────────

    [Fact]
    public void AwayRecapGate_ConsumesOncePerAwayPeriod_DifferentPeriodsConsumeAgain()
    {
        var gate = new AwayRecapGate();
        var awayStart1 = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        var awayStart2 = new DateTime(2026, 6, 1, 14, 0, 0, DateTimeKind.Utc);

        Assert.True(gate.TryConsume(awayStart1));   // first time this period — consumes
        Assert.False(gate.TryConsume(awayStart1));  // same period asked again (duplicate event / repeat tap) — no-op
        Assert.False(gate.TryConsume(awayStart1));  // still no-op

        Assert.True(gate.TryConsume(awayStart2));   // a DIFFERENT away-period — consumes again
        Assert.False(gate.TryConsume(awayStart2));  // and is now throttled too
    }
}
