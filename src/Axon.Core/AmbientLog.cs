namespace Axon.Core;

/// <summary>
/// A small thread-safe in-memory ring of ambient events — the things that happened while the user wasn't
/// interacting (a build finished, a reminder fired while they were busy, a watcher tripped). Two readers:
/// the island's "welcome back" status peek and the per-turn away-recap context. In-memory by design (the recap
/// matters within a session — the PC stays on, the user walks away); capped so it can never grow unbounded.
/// </summary>
public sealed class AmbientLog
{
    public const int Capacity = 50;

    private readonly object _gate = new();
    private readonly List<(DateTime TsUtc, string Text)> _events = new();

    /// <summary>Records an ambient event (no-op for blank text). Oldest entries roll off past <see cref="Capacity"/>.</summary>
    public void Add(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        lock (_gate)
        {
            _events.Add((DateTime.UtcNow, text.Trim()));
            if (_events.Count > Capacity)
                _events.RemoveRange(0, _events.Count - Capacity);
        }
    }

    /// <summary>Events at/after <paramref name="sinceUtc"/>, oldest first.</summary>
    public IReadOnlyList<(DateTime TsUtc, string Text)> Since(DateTime sinceUtc)
    {
        lock (_gate)
            return _events.Where(e => e.TsUtc >= sinceUtc).ToList();
    }
}

/// <summary>
/// PURE composer for the ambient surfaces. <see cref="ComposeGreeting"/> renders the island's "welcome back"
/// status peek; <see cref="ComposeRecap"/> renders the per-turn context recap. Both return null when there is
/// nothing worth saying (no peek, no context block) — silence is the default, presence is the exception.
/// </summary>
public static class AmbientStatus
{
    private const int MaxShown = 3;

    /// <summary>"While you were away: a · b (+2 more)" — or null when nothing happened.</summary>
    public static string? ComposeGreeting(IReadOnlyList<(DateTime TsUtc, string Text)> eventsSinceAway)
    {
        if (eventsSinceAway.Count == 0)
            return null;
        var shown = eventsSinceAway.Take(MaxShown).Select(e => e.Text);
        string more = eventsSinceAway.Count > MaxShown ? $" (+{eventsSinceAway.Count - MaxShown} more)" : "";
        return "While you were away: " + string.Join(" · ", shown) + more;
    }

    /// <summary>The away-recap context block for the model — or null when nothing happened.</summary>
    public static string? ComposeRecap(TimeSpan awayFor, IReadOnlyList<(DateTime TsUtc, string Text)> eventsSinceAway)
    {
        if (eventsSinceAway.Count == 0)
            return null;
        string dur = awayFor.TotalHours >= 1
            ? $"{(int)awayFor.TotalHours}h {awayFor.Minutes}m"
            : $"{Math.Max(1, (int)awayFor.TotalMinutes)} min";
        return $"[The user just returned after being away ~{dur}. While they were away: " +
               string.Join("; ", eventsSinceAway.Select(e => e.Text)) +
               ". Mention this only if relevant or if they ask what happened.]";
    }
}
