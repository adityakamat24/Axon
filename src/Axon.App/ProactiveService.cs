using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>
/// One resolved "next upcoming calendar event" candidate for the meeting-soon nudge (workstream W7), supplied
/// by the injected <c>pollMeetingSoon</c> delegate — App.xaml.cs owns the actual calendar-tool lookup + call
/// (see <see cref="MeetingBriefResolver.ResolveEvent"/> for how the candidate event itself is picked) so
/// <see cref="ProactiveService"/> never touches <see cref="IToolRegistry"/> directly and stays fully testable
/// with a fake clock + a fake delegate. <see cref="EventId"/> is a stable dedupe key (the calendar row's own
/// id when present, else a title+start-time composite — see <see cref="CalendarEventRow"/>) so the SAME event
/// never nudges twice.
/// </summary>
public sealed record MeetingSoonCandidate(string EventId, string Title, DateTime StartUtc);

/// <summary>
/// The proactive engine (Phase 2, extended by workstream C3a, revised by W9): a light background loop that
/// surfaces tasteful, UNSOLICITED nudges without the user pressing the hotkey — starting with an auto
/// morning-briefing at a time the user sets. Reuses the existing unsolicited-turn path
/// (<see cref="CompanionManager.TryRunScheduledTaskAsync"/>, the same route a fired run_as_task reminder
/// takes) and the <see cref="ProactivePolicy"/> taste gates (quiet hours, dedup, rate-limit, category mute,
/// hard daily budget, on/off) PLUS the <see cref="Axon.Core.ProactiveContextGate"/> context gate (DND/
/// fullscreen/locked/recent-input — see <see cref="_contextGate"/>). OFF by default as of workstream W9 — the
/// FIRST briefing never fires for an existing install until <see cref="AppSettings.ProactiveConsentNoticePending"/>
/// is cleared AND the user has explicitly answered Yes to the ask (see <see cref="AppSettings.EnableProactive"/>'s
/// doc). Mirrors the <c>ReminderService</c>/<c>WatcherService</c> background-loop idiom; disposed on app exit.
/// </summary>
public sealed class ProactiveService : IDisposable
{
    /// <summary>The category name the daily morning briefing surfaces under (dedup + mute lookups).</summary>
    public const string BriefingCategory = "Briefing";

    /// <summary>The category name the "meeting in N min" nudge surfaces under (dedup + mute lookups).</summary>
    public const string MeetingSoonCategory = "MeetingSoon";

    /// <summary>Hard daily budget on unsolicited surfaces, any category — "2-5 bad pushes/week kills the channel".</summary>
    private const int DailySurfaceBudget = 6;

    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(60);
    private readonly AppSettings _settings;
    // Fires the briefing with ZERO paid-LLM calls (renders show_briefing directly + a canned spoken line) —
    // → CompanionManager.TryShowBriefingDirectAsync. The bool arg is true only the very FIRST time a briefing
    // ever fires (so the caller can mention "say mute briefings for a week anytime" exactly once). Returns
    // false if deferred (user busy) so we retry next tick.
    private readonly Func<bool, Task<bool>> _fireBriefing;
    // Polls for the next upcoming calendar event (workstream W7). App.xaml.cs owns the actual "is a calendar
    // read-only tool registered? call it" logic; this class only ever sees the resolved candidate (or null).
    // Defaults to "no calendar" so an unwired instance never surfaces anything.
    private readonly Func<Task<MeetingSoonCandidate?>> _pollMeetingSoon;
    // Fires the "meeting soon" nudge (island peek + ambient breadcrumb — App.xaml.cs owns the wiring). Returns
    // false to retry next tick (still inside the lead window); defaults to "handled" so an unwired instance
    // never loops trying to notify.
    private readonly Func<string, Task<bool>> _fireMeetingSoon;
    private readonly Func<DateTime> _nowLocal; // clock seam (defaults to DateTime.Now) — injectable for tests
    private readonly Action _persist;          // persists _settings after a fire (defaults to _settings.Save())
    // Context gate (workstream W9): "is the user looking at something right now that a foreground/voice
    // interruption would clobber" — DND/fullscreen/locked/recent-input. Defaults to an inert always-surface
    // pass-through (see the ctor param doc below); App.xaml.cs wires the real live OS read explicitly. Consulted
    // AFTER ProactivePolicy.Decide (the taste gate) on every gated rule, so either one blocking defers to the
    // next tick — never marks the day/event done.
    private readonly Func<ProactiveDecision> _contextGate;
    private readonly List<DateTime> _recentSurfacesUtc = new();
    private DateOnly _lastBriefingDate = DateOnly.MinValue;
    private DateTime? _lastBriefingUtc;
    private DateTime? _lastMeetingPollUtc;
    private MeetingSoonCandidate? _meetingSoonCandidate;
    private DateTime? _lastMeetingSoonUtc;
    // Bounded BOTH by age (an event >1 day past is pruned) and by count (100) — see PruneFiredMeetingIds.
    private readonly List<(string Id, DateTime StartUtc)> _meetingSoonFired = new();
    private CancellationTokenSource? _cts;

    /// <param name="nowLocal">Local-clock source (Kind=Local). Defaults to <see cref="DateTime.Now"/>; injected in tests.</param>
    /// <param name="persist">Persists settings after a successful fire. Defaults to <see cref="AppSettings.Save()"/>.</param>
    /// <param name="pollMeetingSoon">
    /// Resolves the next upcoming calendar event, or null when no calendar is connected / nothing is upcoming.
    /// Defaults to always-null (feature off until App.xaml.cs wires a real poll).
    /// </param>
    /// <param name="fireMeetingSoon">
    /// Surfaces the "meeting soon" nudge for the given event title; return false to retry next tick. Defaults
    /// to a no-op that reports success (so an unwired instance never retries pointlessly).
    /// </param>
    /// <param name="contextGate">
    /// Resolves the OS-signal context decision (see <see cref="Axon.Core.ProactiveContextGate"/>). Defaults to
    /// an inert always-surface pass-through (mirrors <paramref name="pollMeetingSoon"/>/<paramref name="fireMeetingSoon"/>'s
    /// own "unwired ⇒ never blocks anything" idiom above) — deliberately NOT a live OS read, so a test (or any
    /// other caller) that never supplies this parameter is never at the mercy of the ACTUAL machine's real
    /// lock/DND/fullscreen/idle state. App.xaml.cs wires the real <c>ProactiveContextGate.DecideLive</c> call
    /// explicitly (see the W9 merge notes).
    /// </param>
    public ProactiveService(
        AppSettings settings,
        Func<bool, Task<bool>> fireBriefing,
        Func<DateTime>? nowLocal = null,
        Action? persist = null,
        Func<Task<MeetingSoonCandidate?>>? pollMeetingSoon = null,
        Func<string, Task<bool>>? fireMeetingSoon = null,
        Func<ProactiveDecision>? contextGate = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _fireBriefing = fireBriefing ?? throw new ArgumentNullException(nameof(fireBriefing));
        _nowLocal = nowLocal ?? (() => DateTime.Now);
        _persist = persist ?? (() =>
        {
            try { _settings.Save(); }
            catch (Exception ex) { Logger.Log($"[Proactive] persist last-briefing date failed: {ex.Message}"); }
        });
        _pollMeetingSoon = pollMeetingSoon ?? (() => Task.FromResult<MeetingSoonCandidate?>(null));
        _fireMeetingSoon = fireMeetingSoon ?? (_ => Task.FromResult(true));
        _contextGate = contextGate ?? (() => new ProactiveDecision(true, "no context gate wired"));
        // Restore the last-fired date so an app restart within the 2h late-window does not re-fire today's briefing.
        if (DateOnly.TryParse(_settings.ProactiveLastBriefingDate, out var last))
            _lastBriefingDate = last;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => LoopAsync(_cts.Token));
        Logger.Log("[Proactive] engine started (off until EnableProactive + a briefing time are set)");
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false); } catch { return; } // let startup settle
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Logger.Log($"[Proactive] tick error: {ex.Message}"); }
            try { await Task.Delay(Tick, ct).ConfigureAwait(false); } catch { return; }
        }
    }

    // Internal so tests can drive one tick deterministically without the 20s startup delay + 60s cadence.
    // ct defaults so tests can call TickAsync() directly; the loop always passes its cancellation token.
    internal Task TickAsync(CancellationToken ct = default)
    {
        // Daily surface-budget bookkeeping: reset the persisted counter whenever the local date rolls over.
        // MUST run UNCONDITIONALLY, before the EnableProactive gate below — watcher trips (App.xaml.cs
        // WatcherTripped) and the away-recap peek share this SAME counter and fire even when the
        // morning-briefing feature itself is off. Gating the reset behind EnableProactive left it accumulating
        // forever with proactive disabled, permanently silencing those surfaces once the count crossed the
        // daily budget (the reset that was supposed to give them a fresh day never ran).
        ResetDailyCounterIfDateRolledOver();

        if (!_settings.EnableProactive) return Task.CompletedTask;
        return RunGatedRulesAsync(ct);
        // Future rules (same pattern, each policy-gated): battery-low, download-done.
    }

    /// <summary>Runs every policy-gated proactive rule for this tick, in a stable order.</summary>
    private async Task RunGatedRulesAsync(CancellationToken ct)
    {
        await MaybeMorningBriefingAsync(ct).ConfigureAwait(false);
        await MaybeMeetingSoonAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Resets <see cref="AppSettings.ProactiveSurfaceCountToday"/> to 0 the first tick after the local date rolls over.</summary>
    private void ResetDailyCounterIfDateRolledOver()
    {
        string todayKey = DateOnly.FromDateTime(_nowLocal()).ToString("yyyy-MM-dd");
        if (_settings.ProactiveSurfaceCountDate != todayKey)
        {
            _settings.ProactiveSurfaceCountDate = todayKey;
            _settings.ProactiveSurfaceCountToday = 0;
        }
    }

    private async Task MaybeMorningBriefingAsync(CancellationToken ct)
    {
        // Consent gate (workstream C3a): an existing install whose default was just flipped ON must SEE the
        // one-time "I can give you a morning brief" notice before the engine is allowed to fire anything —
        // App.xaml.cs clears this the moment the notice is shown (or the user declines, which also flips
        // EnableProactive off). A fresh install never sets this (the FirstRunWizard's line covers consent).
        if (_settings.ProactiveConsentNoticePending) return;
        if (!TimeOnly.TryParse(_settings.ProactiveBriefingTime, out var at)) return; // "" or invalid = off
        var now = _nowLocal();
        var nowUtc = now.ToUniversalTime();
        var today = DateOnly.FromDateTime(now);
        // (Daily surface-budget reset now happens unconditionally in TickAsync, before this method is even
        // called — see ResetDailyCounterIfDateRolledOver.)

        if (_lastBriefingDate == today) return;                       // one briefing per day
        var nowTime = TimeOnly.FromDateTime(now);
        if (nowTime < at) return;                                     // not time yet
        if (nowTime - at > TimeSpan.FromHours(2)) { _lastBriefingDate = today; return; } // app started hours late → skip today, don't fire a stale briefing

        DateTime? mutedUntil = MutedUntilUtc(BriefingCategory);
        var d = ProactivePolicy.Decide(
            _settings.EnableProactive, nowUtc, now.Hour,
            _settings.ProactiveQuietStartHour, _settings.ProactiveQuietEndHour,
            _lastBriefingUtc, dedupWindow: TimeSpan.FromHours(12),
            _recentSurfacesUtc, maxPerHour: 4,
            mutedUntil, _settings.ProactiveSurfaceCountToday, DailySurfaceBudget);
        if (!d.Surface) { Logger.Log($"[Proactive] briefing held: {d.Reason}"); return; } // retry next tick within the 2h window

        // Context gate (workstream W9): threaded into every ProactivePolicy.Decide call site alongside it —
        // "should this rule fire AT ALL right now" (quiet hours/dedup/budget = ProactivePolicy; DND/fullscreen/
        // locked/recent-input = this gate). Held exactly like a taste-gate miss: not marked done, retried next
        // tick, so a briefing due while the user is presenting simply waits for a clear moment (still inside
        // the existing 2h late-skip window).
        var ctx = _contextGate();
        if (!ctx.Surface) { Logger.Log($"[Proactive] briefing held (context): {ctx.Reason}"); return; } // retry next tick

        Logger.Log("[Proactive] firing daily briefing (0-LLM direct path)");
        // First-ever fire mentions the "mute briefings for a week" tip exactly once (checked BEFORE this fire
        // records ProactiveLastBriefingDate below).
        bool firstEver = string.IsNullOrEmpty(_settings.ProactiveLastBriefingDate);
        // Fire the 0-LLM direct path. It returns false if the user is mid-interaction OR the board failed to
        // render — in that case DON'T mark today done, so the next tick retries (within the 2h window); only
        // record success when it actually fired.
        bool fired = await _fireBriefing(firstEver).ConfigureAwait(false);
        if (!fired) { Logger.Log("[Proactive] briefing deferred (busy/failed) — will retry"); return; }

        _lastBriefingDate = today;
        _lastBriefingUtc = nowUtc;
        _recentSurfacesUtc.Add(nowUtc);
        _recentSurfacesUtc.RemoveAll(t => t < nowUtc.AddHours(-2));
        // Persist the fired date so a restart within today's late-window does not re-fire the same briefing.
        _settings.ProactiveLastBriefingDate = today.ToString("yyyy-MM-dd");
        _settings.ProactiveSurfaceCountToday++;
        _persist();
    }

    /// <summary>
    /// "Meeting in N min" nudge (workstream W7): polls <see cref="_pollMeetingSoon"/> for the next upcoming
    /// calendar event at most once every 10 minutes (the injected delegate itself no-ops when no calendar
    /// read-only tool is registered), then checks the CACHED candidate against
    /// <see cref="AppSettings.ProactiveMeetingLeadMinutes"/> every tick so the exact lead-time minute is still
    /// caught between polls. Fires <see cref="_fireMeetingSoon"/> at most ONCE per event (tracked by
    /// <see cref="MeetingSoonCandidate.EventId"/> in <see cref="_meetingSoonFired"/>), gated by the same
    /// one-time consent notice + <see cref="ProactivePolicy"/> taste gates as the morning briefing.
    /// </summary>
    private async Task MaybeMeetingSoonAsync(CancellationToken ct)
    {
        if (_settings.ProactiveConsentNoticePending) return; // same one-time consent gate as the briefing
        var now = _nowLocal();
        var nowUtc = now.ToUniversalTime();

        if (_lastMeetingPollUtc is null || nowUtc - _lastMeetingPollUtc.Value >= TimeSpan.FromMinutes(10))
        {
            _lastMeetingPollUtc = nowUtc;
            try { _meetingSoonCandidate = await _pollMeetingSoon().ConfigureAwait(false); }
            catch (Exception ex)
            {
                Logger.Log($"[Proactive] meeting-soon poll failed: {ex.Message}");
                _meetingSoonCandidate = null;
            }
        }

        if (_meetingSoonCandidate is not { } candidate) return; // no calendar connected / nothing upcoming
        PruneFiredMeetingIds(nowUtc);
        if (_meetingSoonFired.Any(f => f.Id == candidate.EventId)) return; // already nudged for this event

        double minutesUntil = (candidate.StartUtc - nowUtc).TotalMinutes;
        int leadMinutes = Math.Max(1, _settings.ProactiveMeetingLeadMinutes);
        if (minutesUntil > leadMinutes || minutesUntil < -2) return; // not yet in the lead window, or already started a while back

        DateTime? mutedUntil = MutedUntilUtc(MeetingSoonCategory);
        var d = ProactivePolicy.Decide(
            _settings.EnableProactive, nowUtc, now.Hour,
            _settings.ProactiveQuietStartHour, _settings.ProactiveQuietEndHour,
            _lastMeetingSoonUtc, dedupWindow: TimeSpan.FromMinutes(5),
            _recentSurfacesUtc, maxPerHour: 4,
            mutedUntil, _settings.ProactiveSurfaceCountToday, DailySurfaceBudget);
        if (!d.Surface) { Logger.Log($"[Proactive] meeting-soon held: {d.Reason}"); return; }

        var ctx = _contextGate(); // W9 context gate — see MaybeMorningBriefingAsync's comment
        if (!ctx.Surface) { Logger.Log($"[Proactive] meeting-soon held (context): {ctx.Reason}"); return; } // retry next tick

        bool fired = await _fireMeetingSoon(candidate.Title).ConfigureAwait(false);
        if (!fired) return; // retry next tick — still inside the lead window

        _meetingSoonFired.Add((candidate.EventId, candidate.StartUtc));
        _lastMeetingSoonUtc = nowUtc;
        _recentSurfacesUtc.Add(nowUtc);
        _recentSurfacesUtc.RemoveAll(t => t < nowUtc.AddHours(-2));
        _settings.ProactiveSurfaceCountToday++;
        _persist();
    }

    /// <summary>Bounds <see cref="_meetingSoonFired"/> by BOTH age (events &gt;1 day past dropped) and count (100).</summary>
    private void PruneFiredMeetingIds(DateTime nowUtc)
    {
        _meetingSoonFired.RemoveAll(f => f.StartUtc < nowUtc.AddDays(-1));
        const int maxTracked = 100;
        if (_meetingSoonFired.Count > maxTracked)
            _meetingSoonFired.RemoveRange(0, _meetingSoonFired.Count - maxTracked);
    }

    /// <summary>This category's "muted until" instant, or null if never muted / the mute already expired.</summary>
    private DateTime? MutedUntilUtc(string category)
    {
        var map = ParseMutedCategories(_settings.ProactiveMutedCategoriesJson);
        return map.TryGetValue(category, out var until) ? until : null;
    }

    // ── Per-category mute map ("mute this type for a week") — small, self-pruning JSON blob ─────────────────
    // Pure + internal so tests (and the set_proactive_mute tool) can drive round-trip + expiry directly.

    private static readonly JsonSerializerOptions MuteJsonOpts = new() { WriteIndented = false };

    internal static IReadOnlyDictionary<string, DateTime> ParseMutedCategories(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, DateTime>();
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(json, MuteJsonOpts);
            return map ?? new Dictionary<string, DateTime>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, DateTime>(); // corrupt/foreign value — fail open (nothing muted)
        }
    }

    internal static string SerializeMutedCategories(IReadOnlyDictionary<string, DateTime> map) =>
        JsonSerializer.Serialize(map, MuteJsonOpts);

    /// <summary>
    /// Mutes <paramref name="category"/> until <paramref name="nowUtc"/> + <paramref name="days"/> (min 1 day),
    /// pruning any ALREADY-expired entries in the same pass so the persisted blob never grows unbounded. Pure —
    /// takes the existing JSON, returns the new JSON; the caller persists it.
    /// </summary>
    internal static string MuteCategory(string? existingJson, string category, int days, DateTime nowUtc)
    {
        var next = new Dictionary<string, DateTime>();
        foreach (var kv in ParseMutedCategories(existingJson))
            if (kv.Value > nowUtc) next[kv.Key] = kv.Value; // drop expired — bounded store
        next[category] = nowUtc.AddDays(Math.Max(1, days));
        return SerializeMutedCategories(next);
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); _cts?.Dispose(); } catch { /* best-effort */ }
    }

    /// <summary>
    /// Wires <see cref="ProactiveContextGate.IsSessionLocked"/> to Windows' session lock/unlock notifications
    /// (workstream W9). Lives here — not in <c>Axon.Core</c> — because <c>Microsoft.Win32.SystemEvents</c> is a
    /// desktop-only surface Axon.Core deliberately avoids depending on (see <see cref="ProactiveContextGate"/>'s
    /// class doc); Axon.App already references it (IslandWindow.xaml.cs's own
    /// <c>SystemEvents.DisplaySettingsChanged</c> subscription). Call ONCE from App startup — never throws
    /// (a subscription failure is logged and the gate simply stays fail-open at its "unlocked" default).
    /// </summary>
    public static void WireSessionLockTracking()
    {
        try
        {
            Microsoft.Win32.SystemEvents.SessionSwitch += (_, e) =>
            {
                if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock)
                    Axon.Core.ProactiveContextGate.IsSessionLocked = true;
                else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock)
                    Axon.Core.ProactiveContextGate.IsSessionLocked = false;
            };
        }
        catch (Exception ex)
        {
            Logger.Log($"[Proactive] session-lock tracking wire failed: {ex.Message}");
        }
    }
}
