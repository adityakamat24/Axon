namespace Axon.Core;

/// <summary>The outcome of a proactive-nudge decision: whether to surface it now, and a short reason (logged).</summary>
public sealed record ProactiveDecision(bool Surface, string Reason);

/// <summary>
/// PURE "should I surface this proactive nudge NOW?" policy — the "never naggy" core of the proactive engine
/// (Phase 2, extended by workstream C3a). No I/O and no clock reads: the caller passes the current time + the
/// recent-surface state, so this is fully unit-testable. Enforces, in order: master on/off → category mute →
/// quiet hours → per-category dedup → hourly rate-limit → hard daily budget. A nudge only surfaces when ALL
/// gates pass.
/// </summary>
public static class ProactivePolicy
{
    /// <summary>
    /// True when the local hour is inside the quiet window <c>[startHour, endHour)</c>. Handles a window that
    /// wraps midnight (e.g. 22→7). <c>start == end</c> means "no quiet window" (never quiet).
    /// </summary>
    public static bool InQuietHours(int localHour, int quietStartHour, int quietEndHour)
    {
        if (quietStartHour == quietEndHour) return false;
        return quietStartHour < quietEndHour
            ? (localHour >= quietStartHour && localHour < quietEndHour)   // same-day window, e.g. 1..7
            : (localHour >= quietStartHour || localHour < quietEndHour);  // wraps midnight, e.g. 22..7
    }

    /// <summary>
    /// Decide whether a nudge of a given category may surface now.
    /// </summary>
    /// <param name="enabled">Master proactive on/off (and per-category, folded in by the caller).</param>
    /// <param name="nowUtc">Current UTC instant (for dedup + rate-limit math).</param>
    /// <param name="nowLocalHour">Current LOCAL hour 0-23 (for quiet hours).</param>
    /// <param name="quietStartHour">Quiet-window start hour, local. Equal to end ⇒ no quiet window.</param>
    /// <param name="quietEndHour">Quiet-window end hour, local.</param>
    /// <param name="lastSameCategoryUtc">When this category last surfaced (UTC), or null if never.</param>
    /// <param name="dedupWindow">Suppress a repeat of the SAME category within this window.</param>
    /// <param name="recentSurfacesUtc">UTC timestamps of ALL recent surfaces (any category) for the rate-limit.</param>
    /// <param name="maxPerHour">Max total nudges allowed in any rolling hour.</param>
    /// <param name="mutedUntilUtc">
    /// This category's "muted until" instant (workstream C3a "mute this type for a week"), or null if never
    /// muted / the mute already expired. The caller resolves this from the persisted per-category map — Decide
    /// stays pure and just compares against <paramref name="nowUtc"/>.
    /// </param>
    /// <param name="surfacesToday">How many unsolicited surfaces (any category) have already fired today.</param>
    /// <param name="maxPerDay">The hard daily budget — "2-5 bad pushes/week kills the channel". Default 6.</param>
    public static ProactiveDecision Decide(
        bool enabled,
        DateTime nowUtc, int nowLocalHour,
        int quietStartHour, int quietEndHour,
        DateTime? lastSameCategoryUtc, TimeSpan dedupWindow,
        IReadOnlyList<DateTime> recentSurfacesUtc, int maxPerHour,
        DateTime? mutedUntilUtc = null,
        int surfacesToday = 0, int maxPerDay = 6)
    {
        if (!enabled) return new(false, "proactive disabled");
        if (mutedUntilUtc is { } mutedUntil && nowUtc < mutedUntil) return new(false, "category muted");
        if (InQuietHours(nowLocalHour, quietStartHour, quietEndHour)) return new(false, "quiet hours");
        if (lastSameCategoryUtc is { } last && nowUtc - last < dedupWindow)
            return new(false, "deduped (recent same-category nudge)");
        int inLastHour = 0;
        for (int i = 0; i < recentSurfacesUtc.Count; i++)
            if (nowUtc - recentSurfacesUtc[i] < TimeSpan.FromHours(1)) inLastHour++;
        if (inLastHour >= maxPerHour) return new(false, "rate-limited");
        if (surfacesToday >= maxPerDay) return new(false, "daily budget reached");
        return new(true, "ok");
    }
}
