namespace Axon.Core;

/// <summary>
/// Decides whether an away-recap PEEK (a silent island status-peek line, not a spoken announcement or a
/// pinned board) may show now.
///
/// <para>Deliberately does <b>not</b> accept or consult the shared daily proactive budget
/// (<c>AppSettings.ProactiveSurfaceCountToday</c>) that watcher trips and the morning briefing share — a
/// peek is already throttled to once per away-period by <c>AwayRecapGate</c> plus a notability check
/// (<c>AwayRecapBoard.Compose</c> returning non-null), which is sufficient throttling for a silent peek that is
/// frequently overwritten within seconds by the ambient-on-open peek (<c>ShowAmbientOpenStatusPeekAsync</c>) the
/// moment the user opens the island. Charging the scarce shared budget for a surface often never seen wastes a
/// slot that watchers/the briefing could otherwise use. Mute/quiet-hours/its own local hourly rate-limit still
/// apply — only the cross-category daily cap is intentionally out of scope, which this signature enforces
/// structurally (there is no parameter through which a caller could wire the shared counter back in).</para>
/// </summary>
public static class AwayRecapPeekGate
{
    public static ProactiveDecision Decide(
        DateTime nowUtc, int nowLocalHour,
        int quietStartHour, int quietEndHour,
        DateTime? lastAwayRecapSurfaceUtc, IReadOnlyList<DateTime> recentAwayRecapSurfacesUtc,
        DateTime? mutedUntilUtc) =>
        ProactivePolicy.Decide(
            enabled: true, nowUtc, nowLocalHour, quietStartHour, quietEndHour,
            lastAwayRecapSurfaceUtc, dedupWindow: TimeSpan.FromMinutes(1), // race-guard — AwayRecapGate already caps to once/away-period
            recentAwayRecapSurfacesUtc, maxPerHour: 2,
            mutedUntilUtc);
            // surfacesToday/maxPerDay intentionally omitted (ProactivePolicy.Decide defaults: 0/6) — a peek
            // is NEVER gated on, or charged against, the shared daily budget.
}
