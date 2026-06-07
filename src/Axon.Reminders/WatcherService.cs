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
}

/// <summary>
/// The background watcher scheduler (mirrors <see cref="ReminderService"/>): a 15s poll loop that checks every
/// active watcher's condition with CHEAP LOCAL reads — one directory listing / process-name set / battery read
/// per sweep, shared across watchers — and raises <see cref="WatcherTripped"/> ON THE EDGE, after marking the
/// watcher fired (one-shot; a slow/failed handler can never re-fire it). No LLM, no network: the paid model runs
/// only in the trip handler (App decides announce vs react-turn). Snapshot sources are injectable for tests.
/// </summary>
public sealed class WatcherService : IAsyncDisposable
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(15);

    private readonly IWatcherStore _store;
    private readonly TimeSpan _pollInterval;
    private readonly Func<string, string, IReadOnlyCollection<string>> _listFiles;
    private readonly Func<IReadOnlySet<string>> _processNames;
    private readonly Func<int?> _batteryPercent;

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;

    // Per-watcher previous snapshots (baseline-first). Keyed by watcher id; pruned as watchers disappear.
    private readonly Dictionary<string, HashSet<string>> _prevFiles = new();
    private readonly Dictionary<string, bool> _prevProcess = new();
    private readonly Dictionary<string, int> _prevBattery = new();

    /// <summary>Raised (awaited) once per trip with the watcher + a human detail line. Mark-fired precedes it.</summary>
    public event Func<WatcherRecord, string, Task>? WatcherTripped;

    public WatcherService(
        IWatcherStore store,
        TimeSpan? pollInterval = null,
        Func<string, string, IReadOnlyCollection<string>>? listFiles = null,
        Func<IReadOnlySet<string>>? processNames = null,
        Func<int?>? batteryPercent = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _listFiles = listFiles ?? ListFilesReal;
        _processNames = processNames ?? ProcessNamesReal;
        _batteryPercent = batteryPercent ?? Win32.GetBatteryPercent;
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
                    default:
                        Logger.Log($"[Watchers] unknown kind '{w.Kind}' — skipped");
                        break;
                }
            }
            catch (Exception ex)
            {
                // A broken condition (folder deleted, access denied) must not kill the sweep for the others.
                Logger.Log($"[Watchers] '{w.Describe}' check failed: {ex.Message}");
                continue;
            }

            if (!fired)
                continue;

            await _store.MarkFiredAsync(w.Id, ct).ConfigureAwait(false); // one-shot: mark BEFORE the handler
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
