using System.Text;
using Axon.Core;
using Axon.Storage;

namespace Axon;

/// <summary>
/// Orchestrates local, bounded, private RECALL capture (workstream F1): a text-first "find that thing I saw"
/// timeline. Privacy IS the product — NO screenshots; on a foreground-window CHANGE it records only
/// {utc, process, window title}, and for the SAME window it additionally samples the visible UIA text at most
/// once per <see cref="TextIntervalSeconds"/> seconds (capped ~4 KB, whitespace-normalized). It NEVER captures
/// when recall is disabled (the OFF-BY-DEFAULT master switch), when the foreground app is a password manager
/// (<see cref="ScreenContext.IsDenylisted"/> — single-sourced, never copied) or a user-excluded app, or when
/// Axon's own window is focused. Persistence + retention/row-cap pruning + consecutive-dedupe live in
/// <see cref="RecallStore"/>.
///
/// <para><b>Seams.</b> Every OS dependency is injected as a delegate so the whole decision + timeline logic is
/// unit-testable headless (no real Win32/UIA): the foreground snapshot, the visible-text read, the settings
/// reads, and the clock. The real app wires them to <c>FocusedApp.Snapshot</c> and <c>UiaReaderService</c> in
/// <c>App.xaml.cs</c>. Cheap by construction: a single light foreground poll (a title read — no UIA) on most
/// ticks; the UIA read fires only on the throttled same-window text branch, on the thread pool.</para>
///
/// <para>NEVER logs captured content — window titles/text are user content. Logs only counts and process
/// names + text lengths (see <see cref="PollOnceAsync"/>).</para>
/// </summary>
public sealed class RecallCaptureService : IDisposable
{
    private readonly RecallStore _store;
    private readonly Func<(string? Process, string? Title)> _snapshot;
    private readonly Func<CancellationToken, Task<string>> _readVisibleText;
    private readonly Func<bool> _isEnabled;
    private readonly Func<int> _retentionDays;
    private readonly Func<string?> _excludedApps;
    private readonly Func<DateTime> _utcNow;

    /// <summary>How often the SAME window's visible text is re-sampled, at most (seconds). Default 30.</summary>
    public int TextIntervalSeconds { get; }

    /// <summary>
    /// Minimum time between two title-CHANGED captures for the SAME process (seconds). Default 15. Kills the
    /// "spinner-glyph churn" bug: a terminal whose title animates between two frames every few seconds looks
    /// like a foreground-window CHANGE on every poll (proc unchanged, title flips) and, pre-fix, wrote a
    /// near-duplicate row every ~3s — 149 of 202 rows in one real capture were exactly this. A genuine switch
    /// AWAY from and back to a DIFFERENT process is never throttled by this (only same-process churn is), and
    /// <see cref="RecallStore"/>'s own (process,title,text) dedupe still guards the exact-same title repeating.
    /// </summary>
    public int MinProcessCaptureIntervalSeconds { get; }

    private readonly int _pollIntervalMs;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private System.Threading.Timer? _timer;
    private bool _started;

    // Timeline state (only ever touched inside the _gate).
    private string? _lastProcess;
    private string? _lastTitle;
    private string _lastTextWindowKey = "";
    private DateTime _lastTextUtc = DateTime.MinValue;

    // Per-process capture throttle state: WHEN a title-changed event was last actually WRITTEN, and for which
    // process — distinct from _lastProcess/_lastTitle above (which track the current foreground window even
    // when a capture was throttled/skipped). Only ever touched inside the _gate.
    private string? _lastCaptureProcess;
    private DateTime _lastCaptureUtc = DateTime.MinValue;

    /// <summary>
    /// Fired after each poll's capture work completes — a TEST SEAM only (internal): the real capture path is
    /// fire-and-forget from a timer, so tests need a way to await a poll's completion before asserting.
    /// </summary>
    internal event Action? PollCompleted;

    public RecallCaptureService(
        RecallStore store,
        Func<(string? Process, string? Title)> snapshot,
        Func<CancellationToken, Task<string>> readVisibleText,
        Func<bool> isEnabled,
        Func<int> retentionDays,
        Func<string?> excludedApps,
        Func<DateTime>? utcNow = null,
        int textIntervalSeconds = 30,
        int pollIntervalMs = 1500,
        int minProcessCaptureIntervalSeconds = 15)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(readVisibleText);
        ArgumentNullException.ThrowIfNull(isEnabled);
        ArgumentNullException.ThrowIfNull(retentionDays);
        ArgumentNullException.ThrowIfNull(excludedApps);

        _store = store;
        _snapshot = snapshot;
        _readVisibleText = readVisibleText;
        _isEnabled = isEnabled;
        _retentionDays = retentionDays;
        _excludedApps = excludedApps;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        TextIntervalSeconds = textIntervalSeconds > 0 ? textIntervalSeconds : 30;
        _pollIntervalMs = pollIntervalMs > 0 ? pollIntervalMs : 1500;
        MinProcessCaptureIntervalSeconds = minProcessCaptureIntervalSeconds > 0 ? minProcessCaptureIntervalSeconds : 15;
    }

    /// <summary>Starts the background foreground poll. Safe to call once; a second call is a no-op.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _timer = new System.Threading.Timer(_ => _ = PollOnceAsync(), null, _pollIntervalMs, _pollIntervalMs);
    }

    /// <summary>Stops the background poll (the toggle going OFF, or Pause, honors it immediately).</summary>
    public void Stop()
    {
        if (!_started) return;
        _started = false;
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>
    /// PURE capture decision: true when a foreground window (<paramref name="process"/>/<paramref name="title"/>)
    /// may be captured under the given settings. Never captures when recall is disabled, when there is no
    /// process, when the process is Axon itself, when it is a password manager
    /// (<see cref="ScreenContext.IsDenylisted"/> — single-sourced), or when it is in the user's
    /// <paramref name="excludedCsv"/> exclusions. Exhaustively unit-testable.
    /// </summary>
    internal static bool ShouldCapture(string? process, string? title, bool enabled, string? excludedCsv)
    {
        if (!enabled) return false;
        if (string.IsNullOrWhiteSpace(process)) return false;
        string p = process.Trim();
        if (p.Equals("axon", StringComparison.OrdinalIgnoreCase)) return false; // never Axon's own windows
        if (ScreenContext.IsDenylisted(p)) return false;                        // password managers (single-sourced)
        if (IsExcluded(p, excludedCsv)) return false;                           // user exclusions
        return true;
    }

    /// <summary>True when <paramref name="process"/> matches a comma-separated exclusion entry (case-insensitive,
    /// a trailing ".exe" on either side ignored).</summary>
    internal static bool IsExcluded(string? process, string? excludedCsv)
    {
        if (string.IsNullOrWhiteSpace(process) || string.IsNullOrWhiteSpace(excludedCsv)) return false;
        string p = Strip(process.Trim());
        foreach (string raw in excludedCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Strip(raw).Equals(p, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static string Strip(string s) =>
        s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s;

    /// <summary>
    /// One poll cycle (the testable core the timer drives). On a foreground-window CHANGE it records a
    /// title-only event and re-arms the same-window text timer; on the SAME window it records a visible-text
    /// event once <see cref="TextIntervalSeconds"/> has elapsed. Never throws.
    /// </summary>
    internal async Task PollOnceAsync()
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return; // a slow poll is still running — skip this tick
        try
        {
            bool enabled = SafeBool(_isEnabled);
            if (!enabled) return;

            (string? proc, string? title) = SafeSnapshot();
            string? excluded = SafeExcluded();
            if (!ShouldCapture(proc, title, enabled, excluded)) return;

            int days = SafeDays();
            string key = (proc ?? "") + "" + (title ?? "");
            bool changed = !string.Equals(proc, _lastProcess, StringComparison.Ordinal) ||
                           !string.Equals(title, _lastTitle, StringComparison.Ordinal);

            if (changed)
            {
                // ALWAYS advance the observed-state trackers on a genuine change, even when the capture below
                // is throttled — _lastProcess/_lastTitle must reflect what we last SAW regardless of whether we
                // wrote a row, or an animated title that happens to cycle back to a value equal to a STALE
                // _lastTitle would be misread as "unchanged" and silently swallow a capture that was legitimately
                // due once the throttle window elapses.
                _lastProcess = proc;
                _lastTitle = title;
                _lastTextWindowKey = key;
                _lastTextUtc = _utcNow(); // start the same-window text throttle from now

                // Per-process capture throttle (kills the spinner-glyph churn bug): the SAME process just
                // re-triggered a "changed" event inside MinProcessCaptureIntervalSeconds of its last ACTUAL
                // capture — most commonly an animated/flickering title, not a real window switch. Skip ONLY the
                // insert; once the window elapses, the next observed change captures normally. A switch to a
                // DIFFERENT process is never throttled (proc must match _lastCaptureProcess).
                bool throttled =
                    string.Equals(proc, _lastCaptureProcess, StringComparison.Ordinal) &&
                    (_utcNow() - _lastCaptureUtc).TotalSeconds < MinProcessCaptureIntervalSeconds;
                if (throttled)
                    return;

                bool added = await _store.AddAsync(proc, title, "", days).ConfigureAwait(false);
                if (added)
                {
                    _lastCaptureProcess = proc;
                    _lastCaptureUtc = _utcNow();
                    Logger.Log($"[Recall] window event captured from {Safe(proc)} (title {Len(title)} chars)");
                }
                return;
            }

            // Same window: sample visible text at most once per interval.
            if (string.Equals(key, _lastTextWindowKey, StringComparison.Ordinal) &&
                (_utcNow() - _lastTextUtc).TotalSeconds >= TextIntervalSeconds)
            {
                _lastTextUtc = _utcNow();
                string text;
                try { text = await _readVisibleText(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log($"[Recall] visible-text read failed: {ex.GetType().Name}"); return; }
                text = NormalizeWhitespace(text);
                if (text.Length == 0) return;
                bool added = await _store.AddAsync(proc, title, text, days).ConfigureAwait(false);
                if (added)
                    Logger.Log($"[Recall] text event captured from {Safe(proc)} ({text.Length} chars)");
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[Recall] poll error: {ex.GetType().Name}");
        }
        finally
        {
            _gate.Release();
            PollCompleted?.Invoke();
        }
    }

    private (string?, string?) SafeSnapshot() { try { return _snapshot(); } catch { return (null, null); } }
    private string? SafeExcluded() { try { return _excludedApps(); } catch { return null; } }
    private int SafeDays() { try { int d = _retentionDays(); return d > 0 ? d : RecallStore.DefaultRetentionDays; } catch { return RecallStore.DefaultRetentionDays; } }
    private static bool SafeBool(Func<bool> f) { try { return f(); } catch { return false; } }

    private static string Safe(string? proc) => string.IsNullOrWhiteSpace(proc) ? "unknown" : proc;
    private static int Len(string? s) => s?.Length ?? 0;

    private static string NormalizeWhitespace(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder(s.Length);
        bool lastSpace = false;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c)) { if (!lastSpace) sb.Append(' '); lastSpace = true; }
            else { sb.Append(c); lastSpace = false; }
        }
        string t = sb.ToString().Trim();
        return t.Length <= RecallStore.MaxTextChars ? t : t[..RecallStore.MaxTextChars];
    }

    public void Dispose()
    {
        Stop();
        _gate.Dispose();
    }
}
