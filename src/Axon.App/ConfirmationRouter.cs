using Axon.Core;

namespace Axon;

/// <summary>
/// PURE, WPF-free FIFO queue that drives the Dynamic Island's inline §12 confirmation chip. The island can
/// receive several confirmations back-to-back (parallel tool-use blocks each open their own gate), and only
/// one chip can be shown at a time — so requests are <em>queued, never replaced</em> (replacing would strand
/// an earlier worker awaiting a decision until its cancellation token eventually fired).
///
/// <para><b>Gate semantics unchanged.</b> The router never creates a <see cref="TaskCompletionSource{TResult}"/>;
/// it carries the one the <c>ConfirmationGate</c> already owns and awaits (see <c>Axon.Safety\ConfirmationGate.cs</c>).
/// Every resolution path — the Approve/Deny buttons here, or the gate's own <c>ct → TrySetResult(false)</c>
/// deny-on-cancel — funnels through <see cref="TaskCompletionSource{TResult}.TrySetResult"/>, so the decision
/// is resolved <em>exactly once</em>: whichever path wins, the rest are harmless no-ops.</para>
///
/// <para><b>Completes-by-any-route.</b> A request can be completed without the chip's buttons ever being
/// clicked — the gate denies on cancel from a worker's own thread. So every enqueued request gets a watcher
/// on its <c>tcs.Task</c>; when the task completes by ANY route the request is pulled out of the current slot
/// or the queue and, if it was the shown item, the next one is promoted and <see cref="CurrentChanged"/> fires.
/// This guarantees no stuck chip and no orphaned queue entry.</para>
///
/// <para><b>WPF-free + testable.</b> Nothing here touches WPF, Win32, or the dispatcher — the
/// <see cref="IslandWindow"/> owns all marshalling and simply reflects <see cref="CurrentChanged"/> /
/// <see cref="Current"/> onto the UI thread. State is guarded by a single lock so the completion watcher
/// (which may fire on a thread-pool thread) and the <see cref="Enqueue"/>/<see cref="Resolve"/> calls are
/// serialized; <see cref="CurrentChanged"/> is always raised OUTSIDE the lock so a handler that calls back
/// into the router cannot deadlock.</para>
/// </summary>
internal sealed class ConfirmationRouter
{
    private readonly object _lock = new();

    // FIFO of requests waiting behind the one currently shown. The shown item is held in _current, NOT at the
    // head of this queue, so "promote the next" is a single Dequeue.
    private readonly Queue<(ConfirmationRequest req, TaskCompletionSource<bool> tcs)> _pending = new();

    private (ConfirmationRequest req, TaskCompletionSource<bool> tcs)? _current;

    // W5: when _current was last populated (Enqueue's immediate-show path, or OnTaskCompleted's promotion of
    // the next queued item) — read back by Resolve so its Logger.Log can report how long the chip actually
    // sat on screen before the human clicked, distinct from ConfirmationGate's end-to-end timing (which also
    // counts time spent queued behind an earlier chip). Guarded by the same _lock as _current.
    private DateTime? _currentShownAtUtc;

    /// <summary>
    /// Raised whenever the currently-shown request changes — with the new request to display, or
    /// <c>null</c> when nothing is pending (the chip should collapse). Always invoked outside the internal
    /// lock. The <see cref="IslandWindow"/> marshals this onto the dispatcher.
    /// </summary>
    internal Action<ConfirmationRequest?>? CurrentChanged;

    /// <summary>The request currently shown, or <c>null</c> when nothing is pending.</summary>
    internal (ConfirmationRequest req, TaskCompletionSource<bool> tcs)? Current
    {
        get { lock (_lock) return _current; }
    }

    /// <summary>
    /// Adds a request to the queue. If nothing is currently shown it becomes the current item immediately and
    /// this returns <c>true</c> (the caller should show the chip); otherwise it waits behind the current item
    /// and this returns <c>false</c>. Either way a watcher is attached so the request is removed if its
    /// <paramref name="tcs"/> completes by any route (e.g. the gate's deny-on-cancel).
    /// </summary>
    internal bool Enqueue(ConfirmationRequest req, TaskCompletionSource<bool> tcs)
    {
        ArgumentNullException.ThrowIfNull(req);
        ArgumentNullException.ThrowIfNull(tcs);

        bool becameCurrent;
        ConfirmationRequest? shown = null;

        lock (_lock)
        {
            if (_current is null)
            {
                _current = (req, tcs);
                _currentShownAtUtc = DateTime.UtcNow;
                becameCurrent = true;
                shown = req;
            }
            else
            {
                _pending.Enqueue((req, tcs));
                becameCurrent = false;
            }
        }

        // Watch for completion by ANY route (button OR the gate's ct → TrySetResult(false)). If the request
        // is resolved without going through Resolve() — or after it — drop it from current/queue and advance.
        // RunContinuationsAsynchronously on the gate's TCS keeps this off the resolver's stack; we add nothing
        // to the resolution contract, only observe it.
        tcs.Task.ContinueWith(
            static (_, state) => ((ConfirmationRouter)state!).OnTaskCompleted(),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        // If it became current, announce it. (When the watcher already fired — a tcs completed before we got
        // here — OnTaskCompleted will have cleared _current and fired CurrentChanged(null); a stale
        // CurrentChanged(shown) is avoided by only announcing the still-current item.)
        if (becameCurrent && shown is not null)
            RaiseCurrentChanged(shown);

        return becameCurrent;
    }

    /// <summary>
    /// Resolves the CURRENTLY-shown request with <paramref name="approved"/> via
    /// <see cref="TaskCompletionSource{TResult}.TrySetResult"/> (exactly-once: a second call, or a resolve that
    /// races the gate's cancel, is a harmless no-op). The actual current-slot advance + <see cref="CurrentChanged"/>
    /// is driven by the completion watcher, so resolution always flows through the single code path in
    /// <see cref="OnTaskCompleted"/> — buttons and cancellation behave identically.
    /// </summary>
    internal void Resolve(bool approved)
    {
        TaskCompletionSource<bool>? tcs;
        ConfirmationRequest? req;
        DateTime? shownAtUtc;
        lock (_lock)
        {
            tcs = _current?.tcs;
            req = _current?.req;
            shownAtUtc = _currentShownAtUtc;
        }

        // W5 approval-chain observability: log the island button click itself — "who" (the PC island surface,
        // as opposed to a paired phone's TryRouteConfirmation) approved/denied and how long the chip was
        // actually visible before the click. The durable, provable audit ROW is written by the orchestrator
        // (see ReasoningOrchestrator's confirm.granted/confirm.denied); this is dev-log observability only.
        if (req is not null)
        {
            double shownMs = shownAtUtc is { } shownAt ? (DateTime.UtcNow - shownAt).TotalMilliseconds : -1;
            Logger.Log($"[ConfirmationRouter] island {(approved ? "Approve" : "Deny")} clicked for {req.ToolName} — shown for {shownMs:0}ms");
        }

        // No current item ⇒ harmless no-op (e.g. a double-click after the chip already resolved).
        tcs?.TrySetResult(approved);
    }

    /// <summary>
    /// Fail-closed-resolves the current AND every queued request to <c>false</c> in a single synchronous pass —
    /// used at shutdown so no worker is left awaiting a decision. Snapshots and clears the slot + queue under the
    /// lock, then calls <see cref="TaskCompletionSource{TResult}.TrySetResult"/>(false) on each OUTSIDE the lock.
    /// Unlike repeated <see cref="Resolve"/> this does not rely on the async completion watcher to advance the
    /// slot, so it never spins; the watchers that fire afterward find an empty router and are harmless no-ops.
    /// </summary>
    internal void FailAllPending()
    {
        var all = new List<TaskCompletionSource<bool>>();
        lock (_lock)
        {
            if (_current is { } cur) all.Add(cur.tcs);
            _current = null;
            _currentShownAtUtc = null;
            while (_pending.Count > 0)
                all.Add(_pending.Dequeue().tcs);
        }

        foreach (var tcs in all)
            tcs.TrySetResult(false);
    }

    /// <summary>
    /// Completion watcher shared by every enqueued request. Removes whichever request just completed: if it is
    /// the current one, promote the next pending request (skipping any that already completed) and fire
    /// <see cref="CurrentChanged"/>; if it is merely queued, drop it from the queue silently. Idempotent and
    /// safe under concurrent completions because all queue mutation is inside the lock and the new-current
    /// notification is raised outside it.
    /// </summary>
    private void OnTaskCompleted()
    {
        bool currentChanged = false;
        ConfirmationRequest? newCurrent = null;

        lock (_lock)
        {
            // Reconcile the current slot: it is "done" when its tcs has completed (by button or by cancel).
            if (_current is { } cur && cur.tcs.Task.IsCompleted)
            {
                // Promote the next request that is still pending a decision; skip any that already completed
                // (their own watcher invocations are no-ops once the queue is drained past them).
                _current = null;
                _currentShownAtUtc = null;
                while (_pending.Count > 0)
                {
                    var next = _pending.Dequeue();
                    if (!next.tcs.Task.IsCompleted)
                    {
                        _current = next;
                        _currentShownAtUtc = DateTime.UtcNow; // W5: promoted item is shown NOW — reset the clock
                        break;
                    }
                }

                currentChanged = true;
                newCurrent = _current?.req;
            }
            else
            {
                // The completed task was a still-queued (not shown) request — purge any completed entries from
                // the queue without disturbing the shown item or its ordering of the live entries.
                if (_pending.Count > 0)
                    PurgeCompletedPending();
            }
        }

        if (currentChanged)
            RaiseCurrentChanged(newCurrent);
    }

    /// <summary>
    /// Removes any already-completed requests from <see cref="_pending"/> while preserving the FIFO order of the
    /// still-live ones. Called under <see cref="_lock"/>.
    /// </summary>
    private void PurgeCompletedPending()
    {
        int count = _pending.Count;
        for (int i = 0; i < count; i++)
        {
            var item = _pending.Dequeue();
            if (!item.tcs.Task.IsCompleted)
                _pending.Enqueue(item);
        }
    }

    private void RaiseCurrentChanged(ConfirmationRequest? req) => CurrentChanged?.Invoke(req);
}
