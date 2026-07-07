namespace Axon;

/// <summary>
/// Buffers host→shell web messages that would otherwise be silently dropped when posted before a
/// board's WebView2 shell is ready to receive them (CoreWebView2 not yet created, or the JS renderer
/// has not yet signalled <c>{type:"ready"}</c> and registered its message listener).
///
/// <para>The proven failure (owner's live log): a briefing's source runs completed and posted their
/// <c>{type:"data"}</c> frames BEFORE WebView2 initialized, so <c>CoreWebView2?.PostWebMessageAsString</c>
/// dropped them on the null-conditional — the user saw only the clock while every log line said ok.
/// This class queues those frames in FIFO order and releases them on the first readiness signal.</para>
///
/// <para>Plain, thread-safe, UI-framework-free (no WPF / WebView2 dependency) so it is unit-testable.
/// Bounded: a shell that never readies cannot grow memory without limit (oldest frame dropped first).</para>
/// </summary>
public sealed class ShellMessageBuffer
{
    private readonly object _lock = new();
    private readonly Queue<string> _pending = new();
    private readonly int _cap;
    private bool _ready;

    /// <param name="cap">Maximum buffered messages before the oldest is dropped. Minimum 1.</param>
    public ShellMessageBuffer(int cap = 512)
    {
        _cap = cap < 1 ? 1 : cap;
    }

    /// <summary>True once the shell has signalled readiness (subsequent messages post through directly).</summary>
    public bool IsReady { get { lock (_lock) return _ready; } }

    /// <summary>Count of buffered messages awaiting flush (diagnostic / test seam).</summary>
    public int PendingCount { get { lock (_lock) return _pending.Count; } }

    /// <summary>
    /// Offers a message. Returns it (to post NOW) when the shell is ready; returns <c>null</c> when the
    /// message was buffered for a later <see cref="MarkReadyAndDrain"/>. When the cap is reached the oldest
    /// buffered message is discarded so the queue stays bounded.
    /// </summary>
    public string? Offer(string json)
    {
        lock (_lock)
        {
            if (_ready) return json;
            while (_pending.Count >= _cap) _pending.Dequeue();
            _pending.Enqueue(json);
            return null;
        }
    }

    /// <summary>
    /// Marks the shell ready and returns the buffered messages in FIFO order so the caller can flush them.
    /// Idempotent: a second call (or one with nothing buffered) returns an empty list.
    /// </summary>
    public IReadOnlyList<string> MarkReadyAndDrain()
    {
        lock (_lock)
        {
            _ready = true;
            if (_pending.Count == 0) return Array.Empty<string>();
            var drained = _pending.ToArray();
            _pending.Clear();
            return drained;
        }
    }

    /// <summary>
    /// Re-arms buffering for a NEW shell about to boot (a full navigation). Only re-arms when a previous
    /// shell had already readied — while first-boot buffering is still in progress (<see cref="IsReady"/>
    /// false) the pending messages belong to the shell that is about to appear and are preserved.
    /// </summary>
    public void RearmForNavigation()
    {
        lock (_lock)
        {
            if (!_ready) return;   // first-boot buffering in progress — keep pending for the incoming shell
            _ready = false;
            _pending.Clear();      // previous shell already drained; nothing buffered belongs to the new one
        }
    }
}
