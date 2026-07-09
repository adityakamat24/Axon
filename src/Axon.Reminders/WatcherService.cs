using System.Diagnostics;
using Axon.Core;

namespace Axon.Reminders;

/// <summary>
/// PURE per-kind watcher condition evaluators — deterministic functions over snapshots, so the trigger logic is
/// unit-testable without filesystems/processes/batteries. Every evaluator is EDGE-triggered against the previous
/// snapshot: the first observation only establishes a baseline (a watcher set while the condition already holds
/// must not instantly fire on pre-existing state — except battery, where "already below" IS the urgent news).
/// </summary>
public static class WatcherEval
{
    /// <summary>New files = current − previous. Null prev ⇒ baseline (no fire).</summary>
    public static (bool Fired, string? Detail) FileAppears(
        IReadOnlySet<string>? prev, IReadOnlyCollection<string> current, string folder)
    {
        if (prev is null)
            return (false, null);
        var fresh = current.Where(f => !prev.Contains(f)).ToList();
        if (fresh.Count == 0)
            return (false, null);
        string names = string.Join(", ", fresh.Take(3).Select(Path.GetFileName));
        string more = fresh.Count > 3 ? $" (+{fresh.Count - 3} more)" : "";
        return (true, $"{names}{more} appeared in {folder}");
    }

    /// <summary>Process presence edge. Null prev ⇒ baseline (no fire).</summary>
    public static (bool Fired, string? Detail) ProcessEdge(
        bool? prev, bool present, bool fireOnStart, string processName)
    {
        if (prev is null || prev == present)
            return (false, null);
        bool fired = fireOnStart ? present : !present;
        return fired
            ? (true, fireOnStart ? $"{processName} started" : $"{processName} closed")
            : (false, null);
    }

    /// <summary>
    /// Battery crossing (or already at/below on FIRST reading — unlike the others, "already low" is exactly
    /// what the user wants to hear about NOW, not after a charge cycle). Null current ⇒ no battery info.
    /// </summary>
    public static (bool Fired, string? Detail) BatteryBelow(int? prev, int? current, int thresholdPercent)
    {
        if (current is not { } cur)
            return (false, null);
        bool wasAbove = prev is null || prev > thresholdPercent;
        return wasAbove && cur <= thresholdPercent
            ? (true, $"battery is at {cur}%")
            : (false, null);
    }

    /// <summary>
    /// C3b: level-crossing edge for a data_threshold watcher (a live market price / weather temperature vs a
    /// fixed value). Mirrors <see cref="BatteryBelow"/>'s contract exactly, generalized to either direction:
    /// an "already tripped" FIRST reading fires immediately (the user asked to be told the moment it's true,
    /// and it already is) — not just future crossings. Null current ⇒ the lookup returned nothing this sweep
    /// (no fire, no state change; the caller leaves the previous value untouched).
    /// </summary>
    /// <param name="prev">The last KNOWN value (not necessarily last sweep's — data_threshold polls on its own cooldown), or null before the first successful read.</param>
    /// <param name="current">This sweep's freshly polled value, or null on a failed/skipped poll.</param>
    /// <param name="comparator">"below" or "above" (case-insensitive; anything else behaves as "below").</param>
    /// <param name="threshold">The value to compare against.</param>
    /// <param name="label">What to call the thing in the detail line (e.g. the symbol/city).</param>
    public static (bool Fired, string? Detail) DataThreshold(
        double? prev, double? current, string comparator, double threshold, string label)
    {
        if (current is not { } cur)
            return (false, null);
        bool above = string.Equals(comparator, "above", StringComparison.OrdinalIgnoreCase);
        bool wasNotTripped = prev is null || (above ? prev <= threshold : prev >= threshold);
        bool nowTripped = above ? cur > threshold : cur < threshold;
        return wasNotTripped && nowTripped
            ? (true, $"{label} is at {cur:0.##}, {(above ? "above" : "below")} {threshold:0.##}")
            : (false, null);
    }
}

/// <summary>
/// The background watcher scheduler (mirrors <see cref="ReminderService"/>): a 15s poll loop that checks every
/// active watcher's condition with CHEAP LOCAL reads — one directory listing / process-name set / battery read
/// per sweep, shared across watchers — and raises <see cref="WatcherTripped"/> ON THE EDGE. By default a
/// watcher fires ONCE and retires (marked fired BEFORE the handler, so a slow/failed handler can never re-fire
/// it). C3b's <see cref="WatcherRecord.Standing"/> mode instead keeps it active and re-arms it once the
/// condition resets and a per-watcher cooldown elapses (see <see cref="WatcherStanding"/>). No LLM, and no
/// network beyond the optional injected <c>data_threshold</c> lookup: the paid model runs only in the trip
/// handler (App decides announce vs react-turn). Snapshot/lookup sources are injectable for tests.
/// </summary>
public sealed class WatcherService : IAsyncDisposable
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(15);

    private readonly IWatcherStore _store;
    private readonly TimeSpan _pollInterval;
    private readonly Func<string, string, IReadOnlyCollection<string>> _listFiles;
    private readonly Func<IReadOnlySet<string>> _processNames;
    private readonly Func<int?> _batteryPercent;
    // C3b: data_threshold's data source. (kindOfData "market"|"weather", symbolOrCity, ct) -> current value, or
    // null on failure/no-data. Injected so this project never takes a hard dependency on Axon.Perception's
    // DataLookupReader — the real adapter (try crypto then stock for "market"; weather straight through) is
    // wired in App.xaml.cs's watcher region, which already owns the shared DataLookupReader instance.
    private readonly Func<string, string, CancellationToken, Task<double?>>? _dataThresholdLookup;
    // C3b: clock seam for the poll-throttle + re-arm cooldown math (mirrors ReminderService.PollOnceAsync's
    // injected "now") — defaults to the real clock; tests inject a controllable one so cooldown boundaries are
    // deterministic instead of needing real sleeps.
    private readonly Func<DateTime> _now;

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;

    // Per-watcher previous snapshots (baseline-first). Keyed by watcher id; pruned as watchers disappear.
    private readonly Dictionary<string, HashSet<string>> _prevFiles = new();
    private readonly Dictionary<string, bool> _prevProcess = new();
    private readonly Dictionary<string, int> _prevBattery = new();
    // C3b: data_threshold's last-known value (both the edge-detection "prev" AND the poll-throttle cache — a
    // sweep that skips the network this tick just re-evaluates against the same cached value, i.e. never fires
    // twice for one still-fresh reading) + when it was last actually POLLED (network-cooldown gate, separate
    // from the fire cooldown below since a fire-once watcher still shouldn't hammer the API while it waits).
    private readonly Dictionary<string, double> _prevDataValue = new();
    private readonly Dictionary<string, DateTime> _lastDataPollUtc = new();
    // C3b: standing-mode re-arm cooldown — last time THIS watcher actually fired (not merely evaluated).
    private readonly Dictionary<string, DateTime> _lastTripUtc = new();

    /// <summary>Raised (awaited) once per trip with the watcher + a human detail line. Mark-fired precedes it.</summary>
    public event Func<WatcherRecord, string, Task>? WatcherTripped;

    public WatcherService(
        IWatcherStore store,
        TimeSpan? pollInterval = null,
        Func<string, string, IReadOnlyCollection<string>>? listFiles = null,
        Func<IReadOnlySet<string>>? processNames = null,
        Func<int?>? batteryPercent = null,
        Func<string, string, CancellationToken, Task<double?>>? dataThresholdLookup = null,
        Func<DateTime>? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _listFiles = listFiles ?? ListFilesReal;
        _processNames = processNames ?? ProcessNamesReal;
        _batteryPercent = batteryPercent ?? Win32.GetBatteryPercent;
        _dataThresholdLookup = dataThresholdLookup;
        _now = nowUtc ?? (() => DateTime.UtcNow);
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_loop is not null)
                return;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => LoopAsync(_cts.Token));
            Logger.Log($"[Watchers] scheduler started (poll every {(int)_pollInterval.TotalSeconds}s)");
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Logger.Error($"[Watchers] sweep failed (continuing): {ex.Message}");
            }

            try { await Task.Delay(_pollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One sweep over every active watcher. Internal so tests drive deterministic sweeps.</summary>
    internal async Task PollOnceAsync(CancellationToken ct = default)
    {
        IReadOnlyList<WatcherRecord> active = await _store.GetActiveAsync(ct).ConfigureAwait(false);

        // Shared per-sweep snapshots, taken lazily ONCE no matter how many watchers use them.
        IReadOnlySet<string>? processes = null;
        int? battery = null;
        bool batteryRead = false;

        foreach (WatcherRecord w in active)
        {
            ct.ThrowIfCancellationRequested();
            bool fired = false;
            string? detail = null;

            try
            {
                switch (w.Kind)
                {
                    case WatcherKinds.FileAppears:
                    {
                        var cur = _listFiles(w.Arg1, string.IsNullOrWhiteSpace(w.Arg2) ? "*" : w.Arg2);
                        _prevFiles.TryGetValue(w.Id, out HashSet<string>? prev);
                        (fired, detail) = WatcherEval.FileAppears(prev, cur, w.Arg1);
                        _prevFiles[w.Id] = new HashSet<string>(cur, StringComparer.OrdinalIgnoreCase);
                        break;
                    }
                    case WatcherKinds.ProcessStarts:
                    case WatcherKinds.ProcessStops:
                    {
                        processes ??= _processNames();
                        bool present = processes.Contains(w.Arg1);
                        bool? prev = _prevProcess.TryGetValue(w.Id, out bool p) ? p : null;
                        (fired, detail) = WatcherEval.ProcessEdge(prev, present,
                            fireOnStart: w.Kind == WatcherKinds.ProcessStarts, w.Arg1);
                        _prevProcess[w.Id] = present;
                        break;
                    }
                    case WatcherKinds.BatteryBelow:
                    {
                        if (!batteryRead) { battery = _batteryPercent(); batteryRead = true; }
                        if (!int.TryParse(w.Arg1, out int threshold))
                            break;
                        int? prev = _prevBattery.TryGetValue(w.Id, out int pb) ? pb : null;
                        (fired, detail) = WatcherEval.BatteryBelow(prev, battery, threshold);
                        if (battery is { } b) _prevBattery[w.Id] = b;
                        break;
                    }
                    case WatcherKinds.DataThreshold:
                    {
                        if (_dataThresholdLookup is null)
                        {
                            Logger.Log($"[Watchers] '{w.Describe}' needs a data lookup but none is wired — skipped");
                            break;
                        }
                        // Network-poll throttle: data_threshold checks the LIVE source at most once per
                        // CooldownSec (default 5 min, floor 1 min) regardless of the 15s sweep cadence, so a
                        // keyless API never gets hammered. Skipped sweeps just re-evaluate nothing this tick —
                        // the cached value (and hence the trip state) is untouched.
                        int cooldownSec = Math.Max(WatcherStanding.MinCooldownSec, w.CooldownSec);
                        bool due = !_lastDataPollUtc.TryGetValue(w.Id, out DateTime lastPoll) ||
                                   (_now() - lastPoll) >= TimeSpan.FromSeconds(cooldownSec);
                        if (!due)
                            break;

                        _lastDataPollUtc[w.Id] = _now();
                        double? cur = await _dataThresholdLookup(w.Arg1, w.Arg2, ct).ConfigureAwait(false);
                        double? prevVal = _prevDataValue.TryGetValue(w.Id, out double pv) ? pv : null;
                        (fired, detail) = WatcherEval.DataThreshold(prevVal, cur, w.Arg3, w.Value ?? 0, w.Arg2);
                        if (cur is { } c) _prevDataValue[w.Id] = c;
                        break;
                    }
                    default:
                        Logger.Log($"[Watchers] unknown kind '{w.Kind}' — skipped");
                        break;
                }
            }
            catch (Exception ex)
            {
                // A broken condition (folder deleted, access denied, data lookup failed) must not kill the
                // sweep for the others.
                Logger.Log($"[Watchers] '{w.Describe}' check failed: {ex.Message}");
                continue;
            }

            if (!fired)
                continue;

            if (w.Standing)
            {
                // C3b re-arm: the per-kind evaluators above are already edge-triggered against the running
                // prev-state (updated unconditionally every sweep, whether or not it fires) — so a standing
                // watcher that ISN'T retired naturally re-arms the moment the condition resets and re-trips.
                // The only extra gate needed here is the cooldown de-bounce, so a borderline/flapping value
                // can't spam: an edge inside the cooldown window is silently dropped (prev-state has already
                // advanced above, so the NEXT genuine reset+re-trip past the cooldown is still tracked right).
                if (!WatcherStanding.ShouldFireStanding(
                        _lastTripUtc.TryGetValue(w.Id, out DateTime lastTrip) ? lastTrip : null,
                        _now(), w.CooldownSec))
                    continue;
                _lastTripUtc[w.Id] = _now(); // gate BEFORE the handler — a slow handler can't force an instant re-fire
                // Stays ACTIVE (never marked fired) — the next reset + edge can trip it again.
            }
            else
            {
                await _store.MarkFiredAsync(w.Id, ct).ConfigureAwait(false); // one-shot: mark BEFORE the handler (default, unchanged)
            }

            Logger.Log($"[Watchers] TRIPPED: {detail}");

            Func<WatcherRecord, string, Task>? handler = WatcherTripped;
            if (handler is not null)
            {
                try { await handler(w, detail!).ConfigureAwait(false); }
                catch (Exception ex) { Logger.Error($"[Watchers] trip handler failed: {ex.Message}"); }
            }
        }
    }

    private static IReadOnlyCollection<string> ListFilesReal(string folder, string pattern) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, pattern, SearchOption.TopDirectoryOnly).ToList()
            : Array.Empty<string>();

    private static IReadOnlySet<string> ProcessNamesReal()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Process p in Process.GetProcesses())
        {
            try { names.Add(p.ProcessName); } catch { }
            finally { p.Dispose(); }
        }
        return names;
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            cts = _cts;
            loop = _loop;
            _loop = null;
        }

        cts?.Cancel();
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); }
            catch { /* best-effort shutdown */ }
        }
        cts?.Dispose();
    }
}
