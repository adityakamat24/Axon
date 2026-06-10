using Axon.Core;

namespace Axon.Reminders;

/// <summary>
/// The background scheduler that fires reminders (AXON_PRD.md §14). It polls the <see cref="IReminderStore"/>
/// on a fixed cadence; for each reminder that has come DUE it marks it fired (so it can never re-announce)
/// and raises <see cref="ReminderDue"/> — which the App wires to a spoken + island alert.
///
/// <para>The scheduler is intentionally tiny and clock-driven: the store does the "what's due" query, so a
/// reminder whose time passed while Axon was closed simply fires on the next poll after launch (late, but
/// not lost). <see cref="PollOnceAsync"/> is the single sweep used by both the loop and the tests, so the
/// fire logic is verifiable offline with a fake store and an injected "now" — no real waiting.</para>
/// </summary>
public sealed class ReminderService : IAsyncDisposable
{
    /// <summary>Default poll cadence — a reminder fires within this long of its due time. Small enough to feel prompt, large enough to be idle-cheap.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(15);

    private readonly IReminderStore _store;
    private readonly TimeSpan _pollInterval;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>
    /// Raised once per reminder the instant it comes due (already marked fired in the store). Awaited
    /// sequentially within a sweep so two simultaneously-due reminders don't talk over each other. A handler
    /// that throws is logged and swallowed — one bad announce never stalls the scheduler.
    /// </summary>
    public event Func<ReminderRecord, Task>? ReminderDue;

    public ReminderService(IReminderStore store, TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _pollInterval = pollInterval ?? DefaultPollInterval;
    }

    /// <summary>
    /// The SOONEST upcoming (not-yet-fired) reminder, or null if none. Feeds the island's live countdown card.
    /// The store returns pending reminders soonest-due first, so this is just the head.
    /// </summary>
    public async Task<ReminderRecord?> GetNextPendingAsync(CancellationToken ct = default)
    {
        IReadOnlyList<ReminderRecord> pending = await _store.GetPendingAsync(ct).ConfigureAwait(false);
        return pending.Count > 0 ? pending[0] : null;
    }

    /// <summary>Starts the poll loop (idempotent — a second call while running is a no-op).</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_loop is not null)
                return;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => LoopAsync(_cts.Token));
        }
        Logger.Log($"[Reminders] scheduler started (poll every {_pollInterval.TotalSeconds:0}s)");
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(DateTime.UtcNow, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A transient DB hiccup must not kill the scheduler — log and keep polling.
                Logger.Error($"[Reminders] poll failed: {ex.Message}");
            }

            try
            {
                await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Runs ONE sweep: fetch everything due as of <paramref name="nowUtc"/>, and for each CONSUME it (BEFORE
    /// announcing, so a slow/failed announce never re-fires it) then raise <see cref="ReminderDue"/>. Consuming
    /// means: a one-shot reminder is marked fired; a <see cref="ReminderRecord.RecurDaily"/> one is RE-ARMED to
    /// the same time tomorrow instead (it stays pending — that's what makes a daily briefing daily). Overdue
    /// daily reminders (machine was off for days) re-arm to the next FUTURE occurrence, not a backlog of fires.
    /// Internal so tests drive a single deterministic sweep with an injected clock.
    /// </summary>
    internal async Task PollOnceAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        IReadOnlyList<ReminderRecord> due = await _store.GetDueAsync(nowUtc, ct).ConfigureAwait(false);
        foreach (ReminderRecord r in due)
        {
            ct.ThrowIfCancellationRequested();

            // Determine effective recurrence: Recur field is canonical; fall back to RecurDaily for old rows.
            string effectiveRecur = !string.IsNullOrEmpty(r.Recur) ? r.Recur
                                  : r.RecurDaily ? "daily"
                                  : "";

            if (!string.IsNullOrEmpty(effectiveRecur))
            {
                // Single code path for all recurrences (daily is just RecurrenceRule("daily")).
                var (rule, parseErr) = RecurrenceRule.TryParse(effectiveRecur);
                if (rule == null)
                {
                    // Unparseable recurrence — fall back to one-shot mark-fired so it doesn't loop forever.
                    Logger.Error($"[Reminders] unparseable recur \"{effectiveRecur}\" on \"{r.Text}\" — marking fired: {parseErr}");
                    await _store.MarkFiredAsync(r.Id, ct).ConfigureAwait(false);
                }
                else
                {
                    // Compute next occurrence AFTER now (local time semantics).
                    DateTime nowLocal = nowUtc.ToLocalTime();
                    DateTime afterLocal = r.DueUtc.ToLocalTime();
                    // Skip any missed slots — always land strictly in the future.
                    DateTime nextLocal = rule.NextOccurrence(afterLocal);
                    while (nextLocal.ToUniversalTime() <= nowUtc)
                        nextLocal = rule.NextOccurrence(nextLocal);
                    await _store.AddAsync(r with { DueUtc = nextLocal.ToUniversalTime(), Fired = false }, ct).ConfigureAwait(false);
                }
            }
            else
            {
                await _store.MarkFiredAsync(r.Id, ct).ConfigureAwait(false);
            }

            Func<ReminderRecord, Task>? handler = ReminderDue;
            if (handler is not null)
            {
                try
                {
                    await handler(r).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Error($"[Reminders] announce failed for \"{r.Text}\": {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Pushes a reminder's due time back (the busy-defer hook: a <see cref="ReminderRecord.RunAsTask"/> reminder
    /// that fired while the user was mid-interaction re-arms a few minutes out instead of being lost). Upserts on
    /// id via the store.
    /// </summary>
    public Task RearmAsync(ReminderRecord r, DateTime newDueUtc, CancellationToken ct = default) =>
        _store.AddAsync(r with { DueUtc = newDueUtc, Fired = false }, ct);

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
