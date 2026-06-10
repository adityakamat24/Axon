namespace Axon.Core;

/// <summary>
/// One scheduled reminder/timer (AXON_PRD.md §14 — "remind me…"/"set a timer…"). Lives in the
/// <c>reminders</c> table on the shared <see cref="Axon.Storage"/> database, so reminders survive
/// restarts: one whose <see cref="DueUtc"/> passed while Axon was closed simply fires the next time it
/// runs. The reminder TEXT is user-authored (the user said "remind me to …"), so it is trusted DATA.
/// <para><see cref="RecurDaily"/> re-arms it +24h on fire instead of marking it fired (daily briefings,
/// standing schedules). <see cref="Recur"/> is the richer recurrence rule string (daily, weekly:MON,
/// weekdays, weekends, monthly:15, cron:…) that supersedes <see cref="RecurDaily"/>. Legacy rows with
/// <see cref="RecurDaily"/>=true and no <see cref="Recur"/> are treated as recur="daily".
/// <see cref="RunAsTask"/> changes what FIRING means: instead of speaking the text verbatim, Axon EXECUTES
/// it as an instruction — one normal LLM turn through the full §12-gated tool loop (the text is still
/// user-authored, so this is the user scheduling their own request, not new authority).</para>
/// </summary>
public sealed record ReminderRecord(
    string Id,
    string Text,
    DateTime DueUtc,
    DateTime CreatedUtc,
    bool Fired,
    bool RecurDaily = false,
    bool RunAsTask = false,
    string Recur = "");

/// <summary>
/// The persistent reminder store. Mirrors <see cref="IMemoryStore"/>'s shape over the shared database:
/// all access is serialized through <c>AxonDatabase.WithConnection</c>, dates round-trip as ISO-8601, and
/// rows are mutable-delete (a cancelled reminder is removed). The background scheduler polls
/// <see cref="GetDueAsync"/>; the <c>list_reminders</c> tool reads <see cref="GetPendingAsync"/>.
/// </summary>
public interface IReminderStore
{
    /// <summary>Persists a new reminder.</summary>
    Task AddAsync(ReminderRecord reminder, CancellationToken ct = default);

    /// <summary>
    /// Reminders that are DUE and not yet fired (<c>due_utc &lt;= nowUtc AND fired = 0</c>), oldest-due
    /// first — what the scheduler announces. An overdue reminder (Axon was closed past its time) is
    /// returned here too, so it fires late rather than being lost.
    /// </summary>
    Task<IReadOnlyList<ReminderRecord>> GetDueAsync(DateTime nowUtc, CancellationToken ct = default);

    /// <summary>Reminders not yet fired, soonest-due first — the upcoming list the user can review/cancel.</summary>
    Task<IReadOnlyList<ReminderRecord>> GetPendingAsync(CancellationToken ct = default);

    /// <summary>Marks the reminder fired so the scheduler never announces it twice. No-op if the id is unknown.</summary>
    Task MarkFiredAsync(string id, CancellationToken ct = default);

    /// <summary>Permanently deletes the reminders with these ids (cancel); returns how many rows were removed.</summary>
    Task<int> CancelAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);
}
