namespace Axon.Core;

/// <summary>
/// PURE composer for the ambient AWAY-RECAP BOARD (workstream C3b) — a heavier, categorized companion to
/// <see cref="AmbientStatus.ComposeGreeting"/>'s one-line "welcome back" peek (workstream C3a). Where the peek
/// fires on ANY idle-return (<c>IdleMonitor.Threshold</c>, 5 min) with a flat "a · b · c" string, the recap
/// board only earns its keep on a genuinely long absence (<see cref="NotableThreshold"/>, 30 min) AND groups
/// what happened per category (watchers / reminders / builds / updates), capped so a busy away-period can't
/// dump a wall of text. Silence stays the contract's default: a short absence, or nothing accumulated, means
/// no recap — <see cref="Compose"/> returns null exactly like <see cref="AmbientStatus.ComposeGreeting"/> does.
///
/// <para><b>Categorization</b> reads the SAME free-text convention <c>App.xaml.cs</c>'s existing
/// <c>_ambient.Add(...)</c> call sites already use (no new tagging needed): reminders prefix
/// <c>"reminder fired: "</c> (<c>CompanionManager.AnnounceReminderAsync</c>), builds prefix <c>"build '"</c>,
/// updates prefix <c>"update "</c> — everything else (raw watcher-trip detail, which carries no prefix) falls
/// to <see cref="Category.Watchers"/>, the plurality default. Meeting recaps do not yet land in
/// <see cref="AmbientLog"/> at all (their board renders directly via <c>MeetingNotesController.showRecap</c>,
/// outside this workstream's owned files) — see the integrator note below.</para>
///
/// <para><b>Wiring (not done here — the call sites live outside this workstream's owned files):</b> render
/// <see cref="Compose"/>'s groups as a BoardSpec v2 board (ops theme, one <c>t:"list"</c> section per
/// non-empty category — see <c>Axon.ShowClipboardTool.Build</c> for the exact JSON shape this codebase already
/// uses) behind a tap on the welcome-back <c>IslandWindow.ShowStatusPeek</c> one-liner, or a
/// "what did I miss" ask. That tap handler / a <c>show_away_recap</c>-style tool registration, and tagging
/// meeting recaps into <see cref="AmbientLog"/>, belong in <c>App.xaml.cs</c> regions (ambient-presence wiring,
/// meeting-notes wiring) this workstream does not own.</para>
/// </summary>
public static class AwayRecapBoard
{
    /// <summary>
    /// Only an absence at least this long earns the heavier categorized board — the lighter 5-minute
    /// <c>IdleMonitor</c> peek/next-turn recap already covers shorter gaps.
    /// </summary>
    public static readonly TimeSpan NotableThreshold = TimeSpan.FromMinutes(30);

    /// <summary>Max lines shown per category before the rest collapse into an overflow count.</summary>
    public const int MaxPerCategory = 5;

    public enum Category { Watchers, Reminders, Builds, Updates, Other }

    /// <summary>One category's capped slice of what happened while the user was away.</summary>
    public sealed record CategoryGroup(Category Category, IReadOnlyList<string> Items, int More);

    /// <summary>Classifies one ambient-log line by the prefix convention its producer already uses.</summary>
    public static Category Categorize(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Category.Other;
        if (text.StartsWith("reminder fired: ", StringComparison.OrdinalIgnoreCase)) return Category.Reminders;
        if (text.StartsWith("build '", StringComparison.OrdinalIgnoreCase)) return Category.Builds;
        if (text.StartsWith("update ", StringComparison.OrdinalIgnoreCase)) return Category.Updates;
        return Category.Watchers; // raw watcher-trip detail carries no prefix — the plurality default
    }

    /// <summary>
    /// True when the absence is long enough AND something accumulated — the recap board's entire gate.
    /// "Nothing accumulates ⇒ nothing shows" even past the threshold; a short-but-busy absence stays quiet too.
    /// </summary>
    public static bool IsNotable(TimeSpan awayFor, int eventCount) =>
        eventCount > 0 && awayFor >= NotableThreshold;

    /// <summary>
    /// Groups events by category (insertion order preserved within each group, oldest first — callers already
    /// pass oldest-first per <see cref="AmbientLog.Since"/>), capped to <see cref="MaxPerCategory"/> with an
    /// overflow count, ordered Watchers → Reminders → Builds → Updates → Other. Returns null exactly when
    /// <see cref="IsNotable"/> says there's nothing worth a board for.
    /// </summary>
    public static IReadOnlyList<CategoryGroup>? Compose(
        TimeSpan awayFor, IReadOnlyList<(DateTime TsUtc, string Text)> events)
    {
        if (!IsNotable(awayFor, events.Count))
            return null;

        return events
            .GroupBy(e => Categorize(e.Text))
            .OrderBy(g => (int)g.Key)
            .Select(g =>
            {
                var all = g.Select(e => e.Text).ToList();
                return new CategoryGroup(g.Key, all.Take(MaxPerCategory).ToList(), Math.Max(0, all.Count - MaxPerCategory));
            })
            .ToList();
    }
}

/// <summary>
/// Throttles the away-recap BOARD to AT MOST ONCE per away-period, keyed on that period's start instant — the
/// same identity <c>IdleMonitor.ReturnedFromAway</c> already raises exactly once per gap. A second call for
/// the SAME away-start is a no-op, so asking "what did I miss?" twice (or a duplicate event) never re-shows a
/// stale board. A DIFFERENT away-start (a later gap) consumes again. Not thread-affine by design — callers own
/// their own instance per surface (e.g. one gate for the tap-to-expand board), mirroring how
/// <see cref="AmbientLog"/> itself is a small, single-purpose, non-static piece of state.
/// </summary>
public sealed class AwayRecapGate
{
    private DateTime? _lastConsumedAwayStartUtc;

    /// <summary>True the first time this away-period is seen; false on any repeat for the same start instant.</summary>
    public bool TryConsume(DateTime awayStartUtc)
    {
        if (_lastConsumedAwayStartUtc == awayStartUtc)
            return false;
        _lastConsumedAwayStartUtc = awayStartUtc;
        return true;
    }
}
