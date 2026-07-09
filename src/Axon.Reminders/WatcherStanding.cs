namespace Axon.Reminders;

/// <summary>
/// PURE cooldown clamp for a standing watcher / a data_threshold watcher's network poll cadence (workstream
/// C3b). No I/O, no clock reads — <see cref="ShouldFireStanding"/> takes "now" and "last trip" as plain
/// values, so it is fully unit-testable.
/// </summary>
public static class WatcherStanding
{
    /// <summary>Default cooldown when the caller doesn't specify one (or specifies 0/negative): 5 minutes.</summary>
    public const int DefaultCooldownSec = 300;

    /// <summary>Floor — never re-arm, or re-poll a data source, faster than once a minute.</summary>
    public const int MinCooldownSec = 60;

    /// <summary>Ceiling — a sane upper bound so a typo (e.g. minutes meant as hours) can't effectively disable re-arm.</summary>
    public const int MaxCooldownSec = 24 * 60 * 60;

    /// <summary>Clamps a user-requested cooldown in MINUTES (null/≤0 ⇒ the default) to [<see cref="MinCooldownSec"/>, <see cref="MaxCooldownSec"/>] seconds.</summary>
    public static int ClampCooldownSec(int? requestedMinutes)
    {
        if (requestedMinutes is not { } m || m <= 0)
            return DefaultCooldownSec;
        long sec = (long)m * 60;
        return (int)Math.Clamp(sec, MinCooldownSec, MaxCooldownSec);
    }

    /// <summary>
    /// True when a standing watcher's fresh edge-trip should actually fire NOW, vs. being suppressed because
    /// it is still cooling down from its last trip. Fire-once (non-standing) watchers never consult this — they
    /// always fire on their one and only edge, exactly as before this workstream.
    /// </summary>
    public static bool ShouldFireStanding(DateTime? lastTripUtc, DateTime nowUtc, int cooldownSec) =>
        lastTripUtc is not { } last || (nowUtc - last) >= TimeSpan.FromSeconds(Math.Max(MinCooldownSec, cooldownSec));
}

/// <summary>PURE cap check so a runaway can't accumulate unbounded standing watchers (workstream C3b).</summary>
public static class WatcherCaps
{
    /// <summary>Hard ceiling on ACTIVE standing watchers at once (across all kinds).</summary>
    public const int MaxStandingWatchers = 10;

    /// <summary>True when adding one more standing watcher would still be at/under the cap.</summary>
    public static bool CanAddStanding(int existingStandingCount) => existingStandingCount < MaxStandingWatchers;
}

/// <summary>
/// PURE routing decision for a watcher's <c>notify</c> mode (workstream C3b "silent widget mode"). "spoken"
/// (default) announces through the normal voice/island path; "silent" never speaks and instead names the
/// pinned board widget (if any) the caller should refresh. No I/O — the actual refresh (via
/// <c>BoardRuntimeRegistry</c>) happens at the call site in App.xaml.cs, which owns the WPF/board dependency
/// this project deliberately does not take on.
/// </summary>
public static class WatcherNotifyRouting
{
    public const string Spoken = "spoken";
    public const string Silent = "silent";

    /// <summary>Normalizes a user-supplied notify value; anything but "silent" (case-insensitive) is "spoken" (the default).</summary>
    public static string Normalize(string? notify) =>
        string.Equals(notify?.Trim(), Silent, StringComparison.OrdinalIgnoreCase) ? Silent : Spoken;

    public static bool IsSilent(string notify) => string.Equals(notify, Silent, StringComparison.OrdinalIgnoreCase);

    /// <summary>The widget board id to refresh on a silent trip, or null when not silent / no widget bound.</summary>
    public static string? WidgetToRefresh(string notify, string? widget) =>
        IsSilent(notify) && !string.IsNullOrWhiteSpace(widget) ? widget!.Trim() : null;
}
