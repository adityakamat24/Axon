namespace Axon;

/// <summary>
/// Bounded per-board context queue. Board interactions whose route is "context" add text
/// entries here; the orchestrator can include them in the next turn's context via
/// <see cref="Dequeue"/>.
///
/// <para>Thread-safe (lock on a private object). Bounded at <see cref="MaxEntries"/> entries so
/// a misbehaving or looping board cannot unboundedly grow RAM or bloat the prompt.</para>
/// </summary>
public sealed class BoardContextQueue
{
    public const int MaxEntries = 10;

    private readonly object _lock = new();
    private readonly Queue<string> _queue = new();

    /// <summary>
    /// Adds a context entry (already sanitised and capped by <see cref="BoardActionRouter"/>).
    /// When the queue is at capacity the oldest entry is evicted to make room.
    /// </summary>
    public void Enqueue(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_lock)
        {
            while (_queue.Count >= MaxEntries)
                _queue.Dequeue(); // evict oldest
            _queue.Enqueue(text);
        }
    }

    /// <summary>
    /// Returns all queued entries as a single formatted string for injection into turn context, then
    /// clears the queue.  Returns null when the queue is empty.
    /// </summary>
    public string? Dequeue()
    {
        lock (_lock)
        {
            if (_queue.Count == 0) return null;
            string result = "Recent board interactions:\n" +
                            string.Join("\n", _queue.Select((t, i) => $"- {t}"));
            _queue.Clear();
            return result;
        }
    }

    /// <summary>Returns the current number of queued entries (for testing).</summary>
    public int Count
    {
        get { lock (_lock) return _queue.Count; }
    }
}
