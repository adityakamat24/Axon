using Axon.Core;

namespace Axon;

/// <summary>
/// The proactive engine (Phase 2): a light background loop that surfaces tasteful, UNSOLICITED nudges without
/// the user pressing the hotkey — starting with an auto morning-briefing at a time the user sets. Reuses the
/// existing unsolicited-turn path (<see cref="CompanionManager.TryRunScheduledTaskAsync"/>, the same route a
/// fired run_as_task reminder takes) and the <see cref="ProactivePolicy"/> taste gates (quiet hours, dedup,
/// rate-limit, on/off). OFF by default — the user opts in (<c>EnableProactive</c> + a briefing time). Mirrors
/// the <c>ReminderService</c>/<c>WatcherService</c> background-loop idiom; disposed on app exit.
/// </summary>
public sealed class ProactiveService : IDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(60);
    private readonly AppSettings _settings;
    // Fires the briefing with ZERO paid-LLM calls (renders show_briefing directly + a canned spoken line) —
    // → CompanionManager.TryShowBriefingDirectAsync. Returns false if deferred (user busy) so we retry next tick.
    private readonly Func<Task<bool>> _fireBriefing;
    private readonly List<DateTime> _recentSurfacesUtc = new();
    private DateOnly _lastBriefingDate = DateOnly.MinValue;
    private DateTime? _lastBriefingUtc;
    private CancellationTokenSource? _cts;

    public ProactiveService(AppSettings settings, Func<Task<bool>> fireBriefing)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _fireBriefing = fireBriefing ?? throw new ArgumentNullException(nameof(fireBriefing));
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

    private Task TickAsync(CancellationToken ct)
    {
        if (!_settings.EnableProactive) return Task.CompletedTask;
        return MaybeMorningBriefingAsync(ct);
        // Future rules (same pattern, each policy-gated): battery-low, download-done, "meeting in N min".
    }

    private async Task MaybeMorningBriefingAsync(CancellationToken ct)
    {
        if (!TimeOnly.TryParse(_settings.ProactiveBriefingTime, out var at)) return; // "" or invalid = off
        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        if (_lastBriefingDate == today) return;                       // one briefing per day
        var nowTime = TimeOnly.FromDateTime(now);
        if (nowTime < at) return;                                     // not time yet
        if (nowTime - at > TimeSpan.FromHours(2)) { _lastBriefingDate = today; return; } // app started hours late → skip today, don't fire a stale briefing

        var d = ProactivePolicy.Decide(
            _settings.EnableProactive, DateTime.UtcNow, now.Hour,
            _settings.ProactiveQuietStartHour, _settings.ProactiveQuietEndHour,
            _lastBriefingUtc, dedupWindow: TimeSpan.FromHours(12),
            _recentSurfacesUtc, maxPerHour: 4);
        if (!d.Surface) { Logger.Log($"[Proactive] briefing held: {d.Reason}"); return; } // retry next tick within the 2h window

        Logger.Log("[Proactive] firing daily briefing (0-LLM direct path)");
        // Fire the 0-LLM direct path. It returns false if the user is mid-interaction — in that case DON'T mark
        // today done, so the next tick retries (within the 2h window); only record success when it actually fired.
        bool fired = await _fireBriefing().ConfigureAwait(false);
        if (!fired) { Logger.Log("[Proactive] briefing deferred (busy) — will retry"); return; }

        _lastBriefingDate = today;
        _lastBriefingUtc = DateTime.UtcNow;
        _recentSurfacesUtc.Add(DateTime.UtcNow);
        _recentSurfacesUtc.RemoveAll(t => t < DateTime.UtcNow.AddHours(-2));
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); _cts?.Dispose(); } catch { /* best-effort */ }
    }
}
