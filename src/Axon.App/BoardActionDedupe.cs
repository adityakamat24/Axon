namespace Axon;

/// <summary>
/// Guards <c>App.HandleBoardAction</c> against a duplicate dispatch of the SAME (board, route, args)
/// arriving within a short window — belt-and-braces alongside the JS-side click-guard
/// (axboard.js's actionOnCooldown/recordActionCooldown), for the race where a click still slips
/// past that guard (e.g. two independent postMessage frames from a rapid double-tap). Observed live:
/// one tap on a board checklist produced two <c>task_toggle</c> calls ~800ms apart — toggle, then
/// revert.
///
/// <para>Bounded LRU: a chatty board cannot grow this without limit (the oldest entries are evicted
/// once the cap is hit); entries also expire after <see cref="Window"/> so a legitimate repeat action
/// after the window is never blocked.</para>
/// </summary>
internal static class BoardActionDedupe
{
    private const int Cap = 64;

    /// <summary>Duplicate dispatches of the same signature within this window are dropped.</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(1);

    private static readonly Dictionary<string, DateTime> _seen = new(StringComparer.Ordinal);
    private static readonly object _lock = new();

    /// <summary>
    /// Returns true if this (boardId, route, argsJson) signature should be dispatched now — false if
    /// an identical signature was already dispatched within <see cref="Window"/> (a duplicate to
    /// drop). Records the signature's timestamp as a side effect of a true result (a dropped
    /// duplicate does NOT refresh the timestamp, so the window is measured from the ORIGINAL
    /// dispatch, not from each successive duplicate).
    /// </summary>
    internal static bool ShouldDispatch(string boardId, string route, string argsJson, DateTime utcNow)
    {
        // Pipe-separated with each segment length-prefixed would be airtight, but boardId/route
        // are app-controlled identifiers (never attacker free text) and argsJson is the LAST
        // segment, so a "|"-joined key cannot ambiguously straddle a boundary in practice.
        string key = SafeSeg(boardId) + "|" + SafeSeg(route) + "|" + SafeSeg(argsJson);
        lock (_lock)
        {
            if (_seen.TryGetValue(key, out DateTime last) && utcNow - last < Window)
                return false;

            _seen[key] = utcNow;

            if (_seen.Count > Cap)
            {
                // Evict the stalest entries first — cheap bound, only runs once over cap.
                var stale = new List<string>();
                foreach (var kv in _seen)
                    stale.Add(kv.Key);
                stale.Sort((a, b) => _seen[a].CompareTo(_seen[b]));
                int toRemove = _seen.Count - Cap;
                for (int i = 0; i < toRemove; i++)
                    _seen.Remove(stale[i]);
            }
            return true;
        }
    }

    private static string SafeSeg(string value) => value ?? string.Empty;

    /// <summary>Test-only reset so tests don't leak state between cases (the map is process-static).</summary>
    internal static void ResetForTests()
    {
        lock (_lock) { _seen.Clear(); }
    }
}
